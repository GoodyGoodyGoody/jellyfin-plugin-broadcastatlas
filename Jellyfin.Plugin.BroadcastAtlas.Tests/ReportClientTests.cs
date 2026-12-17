using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.BroadcastAtlas.Core;

namespace Jellyfin.Plugin.BroadcastAtlas.Tests;

public class ReportClientTests
{
    // The API's key shape: "bar_" and 43 base64url characters.
    private static readonly string Key = "bar_" + new string('A', 43);
    private static readonly string OtherKey = "bar_" + new string('B', 43);
    private static readonly string TestKey = "bar_" + new string('T', 43);

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-16T11:00:15Z", CultureInfo.InvariantCulture);

    private static ReadyReportBatch Batch() => new(
        DateTimeOffset.Parse("2026-12-16T10:00:00Z", CultureInfo.InvariantCulture),
        DateTimeOffset.Parse("2026-12-16T11:00:00Z", CultureInfo.InvariantCulture),
        new List<ReportEntryPayload>
        {
            new() { Channel = "DWNews.de@SD", Minutes = 15 },
            new() { Channel = "BBCNews.uk", Minutes = 3 },
        });

    private static (BroadcastAtlasReportClient Client, FakeHandler Http, FakeSettings Settings) Make(FakeSettings? settings = null)
    {
        var http = new FakeHandler();
        settings ??= new FakeSettings();
        var client = new BroadcastAtlasReportClient(new HttpClient(http), settings, "jellyfin-plugin-broadcastatlas", "1.0.0.0");
        return (client, http, settings);
    }

    private static Func<HttpResponseMessage> Json(HttpStatusCode status, string body) =>
        () => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static string Accepted(string key, bool test = false) =>
        "{\"key\":\"" + key + "\",\"report_id\":\"6f1c1d2e-3b4a-4c5d-8e6f-7a8b9c0d1e2f\",\"test\":" + (test ? "true" : "false") +
        ",\"dropped\":0,\"accepted_minutes\":" + (test ? "0" : "18") + ",\"held_minutes\":0,\"rejected_minutes\":0}";

    [Fact]
    public void TheReportIsExactlyTheApiFormat()
    {
        var (client, _, _) = Make();
        var json = BroadcastAtlasReportClient.SerializePayload(client.BuildPayload(Batch(), Key));
        var fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "report-example.json")).Trim();
        Assert.Equal(fixture, json);

        // No key yet: the field is left out and the API makes one.
        var first = BroadcastAtlasReportClient.SerializePayload(client.BuildPayload(Batch(), null));
        Assert.DoesNotContain("\"key\"", first, StringComparison.Ordinal);
        Assert.StartsWith("{\"app\":{\"name\":\"jellyfin-plugin-broadcastatlas\"", first, StringComparison.Ordinal);

        // Only channel IDs, minutes, the period and the app: nothing about users or devices.
        foreach (var word in new[] { "user", "device", "session", "library", "path", "url" })
        {
            Assert.DoesNotContain(word, json, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task TheFirstReportGetsAKeyAndLaterOnesSendIt()
    {
        var (client, http, settings) = Make();
        http.Responses.Enqueue(Json(HttpStatusCode.OK, Accepted(Key)));
        await client.SendBatchAsync(Batch(), Now, CancellationToken.None);

        var sent = Assert.Single(http.Requests);
        Assert.Equal("https://broadcastatlas.com/api/v1/report", sent.Uri.ToString());
        Assert.DoesNotContain("\"key\"", sent.Body, StringComparison.Ordinal);
        Assert.Equal(Key, settings.ReportingKey);
        Assert.StartsWith("Sent (2 channels, 18 min counted)", settings.LastReportResult, StringComparison.Ordinal);
        Assert.Equal("2026-12-16T11:00:15.000Z", settings.LastReportTimeUtc);

        http.Responses.Enqueue(Json(HttpStatusCode.OK, Accepted(Key)));
        await client.SendBatchAsync(Batch(), Now.AddHours(1), CancellationToken.None);
        Assert.Contains("\"key\":\"" + Key + "\"", http.Requests[1].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A401ForgetsTheKey()
    {
        var (client, http, settings) = Make(new FakeSettings { ReportingKey = Key });
        http.Responses.Enqueue(Json(HttpStatusCode.Unauthorized, "{\"error\":{\"code\":\"unknown_key\",\"message\":\"x\"}}"));
        await client.SendBatchAsync(Batch(), Now, CancellationToken.None);
        Assert.Single(http.Requests);
        Assert.Equal(string.Empty, settings.ReportingKey);
        Assert.True(client.CanSend(Now));
    }

    [Fact]
    public async Task A403StopsReportingForGood()
    {
        var (client, http, settings) = Make(new FakeSettings { ReportingKey = Key });
        http.Responses.Enqueue(Json(HttpStatusCode.Forbidden, "{\"error\":{\"code\":\"blocked\",\"message\":\"x\"}}"));
        await client.SendBatchAsync(Batch(), Now, CancellationToken.None);
        Assert.True(settings.KeyBlocked);
        Assert.False(client.CanSend(Now.AddDays(3)));
        await client.SendBatchAsync(Batch(), Now.AddHours(1), CancellationToken.None);
        Assert.Single(http.Requests);
        Assert.Contains("403", settings.LastReportResult, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task WaitsAsLongAsRetryAfterSays(HttpStatusCode status)
    {
        var (client, http, settings) = Make(new FakeSettings { ReportingKey = Key });
        http.Responses.Enqueue(() =>
        {
            var response = Json(status, "{\"error\":{\"code\":\"rate_limited\",\"message\":\"x\"}}")();
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(1800));
            return response;
        });
        await client.SendBatchAsync(Batch(), Now, CancellationToken.None);
        Assert.Single(http.Requests);
        Assert.False(client.CanSend(Now.AddMinutes(29)));
        Assert.True(client.CanSend(Now.AddMinutes(31)));
        Assert.Equal(Key, settings.ReportingKey);
    }

    [Fact]
    public async Task OtherFailuresAreDroppedWithoutRetrying()
    {
        var (client, http, settings) = Make(new FakeSettings { ReportingKey = Key });
        http.Responses.Enqueue(Json(HttpStatusCode.InternalServerError, "oops"));
        await client.SendBatchAsync(Batch(), Now, CancellationToken.None);
        Assert.Single(http.Requests);
        Assert.Contains("HTTP 500", settings.LastReportResult, StringComparison.Ordinal);
        Assert.True(client.CanSend(Now));

        http.Responses.Enqueue(() => throw new HttpRequestException("no route"));
        await client.SendBatchAsync(Batch(), Now.AddHours(1), CancellationToken.None);
        Assert.Equal(2, http.Requests.Count);
        Assert.StartsWith("Could not reach Broadcast Atlas", settings.LastReportResult, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TestModeAsksForATestKeyFirstAndNeverSendsWithoutOne()
    {
        var (client, http, settings) = Make(new FakeSettings { TestMode = true, ReportingKey = OtherKey });
        http.Responses.Enqueue(Json(HttpStatusCode.ServiceUnavailable, "{\"error\":{\"code\":\"unavailable\",\"message\":\"x\"}}"));
        await client.SendBatchAsync(Batch(), Now, CancellationToken.None);
        var keyRequest = Assert.Single(http.Requests);
        Assert.Equal("https://broadcastatlas.com/api/v1/report/key?test=1", keyRequest.Uri.ToString());
        Assert.Equal("{\"app\":{\"name\":\"jellyfin-plugin-broadcastatlas\",\"version\":\"1.0.0.0\"}}", keyRequest.Body);

        var (later, http2, settings2) = Make(new FakeSettings { TestMode = true, ReportingKey = OtherKey });
        http2.Responses.Enqueue(Json(HttpStatusCode.OK, "{\"key\":\"" + TestKey + "\",\"test\":true}"));
        http2.Responses.Enqueue(Json(HttpStatusCode.OK, Accepted(TestKey, test: true)));
        await later.SendBatchAsync(Batch(), Now, CancellationToken.None);
        Assert.Equal(2, http2.Requests.Count);
        Assert.Contains("\"key\":\"" + TestKey + "\"", http2.Requests[1].Body, StringComparison.Ordinal);
        Assert.Equal(TestKey, settings2.TestKey);
        Assert.Equal(OtherKey, settings2.ReportingKey); // the live key is never used or replaced in test mode
        Assert.StartsWith("Test report accepted", settings2.LastReportResult, StringComparison.Ordinal);
        Assert.Empty(settings.TestKey);
    }

    [Fact]
    public async Task SwitchedOffSendsNothing()
    {
        var (client, http, _) = Make(new FakeSettings { Enabled = false });
        await client.SendBatchAsync(Batch(), Now, CancellationToken.None);
        Assert.Empty(http.Requests);
        Assert.False(client.CanSend(Now));
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public List<(Uri Uri, string Body)> Requests { get; } = new();

        public Queue<Func<HttpResponseMessage>> Responses { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            Requests.Add((request.RequestUri!, body));
            return Responses.Dequeue()();
        }
    }

    private sealed class FakeSettings : IReportSettingsSnapshot
    {
        public bool Enabled { get; set; } = true;

        public bool TestMode { get; set; }

        public string ReportingKey { get; set; } = string.Empty;

        public string TestKey { get; set; } = string.Empty;

        public bool KeyBlocked { get; set; }

        public string LastReportTimeUtc { get; private set; } = string.Empty;

        public string LastReportResult { get; private set; } = string.Empty;

        public void Update(Action<ReportSettingsUpdate> mutate)
        {
            var patch = new ReportSettingsUpdate();
            mutate(patch);
            ReportingKey = patch.ReportingKey ?? ReportingKey;
            TestKey = patch.TestKey ?? TestKey;
            KeyBlocked = patch.KeyBlocked ?? KeyBlocked;
            LastReportTimeUtc = patch.LastReportTimeUtc ?? LastReportTimeUtc;
            LastReportResult = patch.LastReportResult ?? LastReportResult;
        }
    }
}
