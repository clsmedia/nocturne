using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;

namespace Nocturne.API.Tests.Integration;

/// <summary>
/// A v3 profile create whose identifier names a stored profile replaces it as a PUT does and is answered as a
/// deduplication; a create whose identifier names a deleted profile writes nothing.
/// </summary>
[Collection(ApiIntegrationShards.Five)]
[Trait("Category", "Integration")]
public class V3ProfileCreateDeduplicationIntegrationTests : ApiIntegrationTestBase
{
    private readonly string Id = Guid.NewGuid().ToString("N")[..24];

    public V3ProfileCreateDeduplicationIntegrationTests(ApiIntegrationTestFixture fixture, ITestOutputHelper output)
        : base(fixture, output) { }

    private static readonly string CreatedAt = DateTimeOffset.UtcNow.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
    private static readonly long Date = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static readonly string StartDate = DateTimeOffset.UtcNow.AddHours(-1).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private static object StoreData(double dia) => new
    {
        dia,
        carbratio = new[] { new { time = "00:00", value = 10, timeAsSeconds = 0 } },
        sens = new[] { new { time = "00:00", value = 50, timeAsSeconds = 0 } },
        basal = new[] { new { time = "00:00", value = 1.0, timeAsSeconds = 0 } },
        target_low = new[] { new { time = "00:00", value = 80, timeAsSeconds = 0 } },
        target_high = new[] { new { time = "00:00", value = 120, timeAsSeconds = 0 } },
        units = "mg/dl",
        timezone = "UTC",
    };

    private JsonObject Document(string idField, params string[] stores)
    {
        var document = JsonSerializer.SerializeToNode(new
        {
            created_at = CreatedAt,
            date = Date,
            defaultProfile = stores[0],
            startDate = StartDate,
            store = stores.ToDictionary(store => store, _ => StoreData(3)),
        })!.AsObject();
        document[idField] = Id;
        return document;
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    private async Task<string[]> StoresAsync(HttpClient client)
    {
        var response = await client.GetAsync($"/api/v3/profile/{Id}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await ReadAsync(response)).GetProperty("result").GetProperty("store").EnumerateObject()
            .Select(store => store.Name).Order().ToArray();
    }

    [Theory]
    [InlineData("_id")]
    [InlineData("identifier")]
    public async Task ACreateOfAStoredId_ReplacesTheDocument_AndAnswersADeduplication(string idField)
    {
        var client = CreateAuthenticatedClient();
        var first = await client.PostAsJsonAsync("/api/v3/profile", Document(idField, "A", "B"));
        first.StatusCode.Should().Be(HttpStatusCode.Created, await first.Content.ReadAsStringAsync());
        (await StoresAsync(client)).Should().Equal("A", "B");

        var second = await client.PostAsJsonAsync("/api/v3/profile", Document(idField, "A"));

        second.StatusCode.Should().Be(HttpStatusCode.OK, await second.Content.ReadAsStringAsync());
        var answer = await ReadAsync(second);
        answer.GetProperty("isDeduplication").GetBoolean().Should().BeTrue();
        answer.GetProperty("identifier").GetString().Should().Be(Id);
        (await StoresAsync(client)).Should().Equal(["A"], "the store the second document dropped is deleted");
        var listed = (await ReadAsync(await client.GetAsync("/api/v3/profile?limit=100"))).GetProperty("result").EnumerateArray();
        listed.Should().ContainSingle();
    }

    [Fact]
    public async Task ACreateOfAStoredId_ThatChangesAnImmutableField_IsRefusedAsAPutIs()
    {
        var client = CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/v3/profile", Document("_id", "A", "B"))).StatusCode.Should().Be(HttpStatusCode.Created);
        var changed = Document("_id", "A");
        changed["date"] = Date - 60_000;

        var response = await client.PostAsJsonAsync("/api/v3/profile", changed);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        (await StoresAsync(client)).Should().Equal("A", "B");
    }

    [Fact]
    public async Task ACreateOfADeletedId_AnswersADeduplication_AndWritesNothing()
    {
        var client = CreateAuthenticatedClient();
        (await client.PostAsJsonAsync("/api/v3/profile", Document("_id", "A"))).StatusCode.Should().Be(HttpStatusCode.Created);
        (await client.DeleteAsync($"/api/v3/profile/{Id}")).StatusCode.Should().Be(HttpStatusCode.OK);

        var response = await client.PostAsJsonAsync("/api/v3/profile", Document("_id", "A"));

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await ReadAsync(response)).GetProperty("isDeduplication").GetBoolean().Should().BeTrue();
        (await client.GetAsync($"/api/v3/profile/{Id}")).StatusCode.Should().Be(HttpStatusCode.Gone);
        (await ReadAsync(await client.GetAsync("/api/v3/profile?limit=100"))).GetProperty("result").EnumerateArray().Should().BeEmpty();
    }
}
