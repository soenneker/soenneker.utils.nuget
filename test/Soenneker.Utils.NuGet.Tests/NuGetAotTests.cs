using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Soenneker.NuGet.Client.Abstract;
using Soenneker.Utils.NuGet.Responses.Catalog.Partials;

namespace Soenneker.Utils.NuGet.Tests;

public sealed class NuGetAotTests
{
    [Test]
    public async ValueTask Descending_versions_preserve_equal_precedence_order(CancellationToken cancellationToken)
    {
        using var client = new FakeClient();
        var util = new NuGetUtil(NullLogger<NuGetUtil>.Instance, client);
        var versions = await util.GetAllListedVersions("Example", true, "https://example.invalid/v3/index.json", cancellationToken);
        if (versions is not ["3.0.0-beta", "2.0.0+first", "2.0.0+second", "1.2.0"])
            throw new Exception($"Unexpected version order {string.Join(", ", versions)}");
    }

    [Test]
    public async ValueTask Service_index_uses_generated_response_metadata(CancellationToken cancellationToken)
    {
        using var client = new FakeClient();
        var util = new NuGetUtil(NullLogger<NuGetUtil>.Instance, client);
        var index = await util.GetIndex("https://example.invalid/v3/index.json", cancellationToken: cancellationToken);
        if (index.Resources?.Count != 1 || index.Resources[0].Type != "SearchQueryService")
            throw new Exception("Generated response metadata did not preserve NuGet property names.");
    }

    [Test]
    public void Repository_converter_supports_string_object_and_null()
    {
        var converter = new NuGetRepositoryConverter();
        foreach (string json in new[] { "\"https://example.invalid/repo\"", "{\"url\":\"https://example.invalid/repo\",\"branch\":\"main\"}" })
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json));
            reader.Read();
            NuGetRepository? value = converter.Read(ref reader, typeof(NuGetRepository), NuGetAotContext.Default.Options);
            if (value?.Url != "https://example.invalid/repo") throw new Exception("Repository conversion failed.");
            using var stream = new System.IO.MemoryStream();
            using (var writer = new Utf8JsonWriter(stream)) converter.Write(writer, value, NuGetAotContext.Default.Options);
            if (!Encoding.UTF8.GetString(stream.ToArray()).Contains("example.invalid")) throw new Exception("Repository serialization failed.");
        }
        var nullReader = new Utf8JsonReader("null"u8);
        nullReader.Read();
        if (converter.Read(ref nullReader, typeof(NuGetRepository), NuGetAotContext.Default.Options) is not null)
            throw new Exception("Null repository changed.");
    }

    [Test]
    public async ValueTask Latest_version_preserves_first_stable_tie_and_ignores_prereleases(CancellationToken cancellationToken)
    {
        using var client = new FakeClient();
        var util = new NuGetUtil(NullLogger<NuGetUtil>.Instance, client);
        string? result = await util.GetLatestListedVersion("Example", "https://example.invalid/v3/index.json", cancellationToken);
        if (result != "2.0.0+first")
            throw new Exception($"Unexpected stable version {result}");
    }

    [Test]
    public async ValueTask Dependency_cycles_and_duplicate_ranges_are_processed_once(CancellationToken cancellationToken)
    {
        using var client = new FakeClient();
        var util = new NuGetUtil(NullLogger<NuGetUtil>.Instance, client);
        var dependencies = await util.GetTransitiveDependencies("a", "1.0.0", "https://example.invalid/graph", cancellationToken);
        if (dependencies.Count != 2 || dependencies[0].Key != "b" || dependencies[1].Key != "a" || client.Handler.CatalogReads != 2)
            throw new Exception("Expected one catalog request per package and unique dependencies in traversal order.");

        dependencies.Clear();
        var cached = await util.GetTransitiveDependencies("A", "1.0.0", "https://example.invalid/graph", cancellationToken);
        if (cached.Count != 2 || cached[0].Key != "b" || cached[1].Key != "a" || client.Handler.CatalogReads != 2)
            throw new Exception("Caller changes must not affect the cached traversal.");
        cached.Clear();
        var next = await util.GetTransitiveDependencies("a", "1.0.0", "https://example.invalid/graph", cancellationToken);
        if (next.Count != 2 || client.Handler.CatalogReads != 2)
            throw new Exception("Each cache hit must return an independent list.");
    }

    [Test]
    public async ValueTask Owner_totals_use_versions_and_fall_back_to_package_counts(CancellationToken cancellationToken)
    {
        using var client = new FakeClient();
        var util = new NuGetUtil(NullLogger<NuGetUtil>.Instance, client);
        const string source = "https://example.invalid/owners";
        var packages = await util.GetAllPackages("test", source, cancellationToken);
        int total = await util.GetTotalDownloads("test", source, cancellationToken);
        if (packages.Count != 2 || total != 15)
            throw new Exception($"Unexpected owner results {packages.Count}, {total}");
    }

    private sealed class FakeClient : INuGetClient
    {
        public FakeHandler Handler { get; } = new();
        private readonly HttpClient _client;

        public FakeClient() => _client = new HttpClient(Handler);
        public ValueTask<HttpClient> Get(CancellationToken cancellationToken = default) => ValueTask.FromResult(_client);
        public void Dispose() => _client.Dispose();
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public int CatalogReads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? path = request.RequestUri?.AbsolutePath;
            if (path is "/a" or "/b" && ++CatalogReads > 2)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));

            string json = path switch
            {
                "/search" => """
                    {"data":[{"id":"example","versions":[{"version":"1.2.0"},{"version":"2.0.0+first"},{"version":"3.0.0-beta"},{"version":"2.0.0+second"}]}]}
                    """,
                "/owners" => """{"resources":[{"@id":"https://example.invalid/owner-search","@type":"SearchQueryService"}]}""",
                "/owner-search" => """
                    {"data":[{"id":"a","owners":["TEST"],"totalDownloads":300,"versions":[{"downloads":3},{"downloads":7}]},
                             {"id":"b","owners":["other","test"],"totalDownloads":5},{"id":"c","owners":["other"],"totalDownloads":30}]}
                    """,
                "/graph" => """{"resources":[{"@id":"https://example.invalid/reg/","@type":"RegistrationsBaseUrl"}]}""",
                "/reg/a/1.0.0.json" => """{"catalogEntry":"https://example.invalid/a"}""",
                "/reg/b/1.0.0.json" => """{"catalogEntry":"https://example.invalid/b"}""",
                "/a" => """{"dependencyGroups":[{"dependencies":[{"id":"b","range":"[1.0.0, )"},{"id":"B","range":"[1.0.0]"}]}]}""",
                "/b" => """{"dependencyGroups":[{"dependencies":[{"id":"a","range":"[1.0.0]"}]}]}""",
                _ => """{"version":"3.0.0","resources":[{"@id":"https://example.invalid/search","@type":"SearchQueryService"}]}"""
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}

[JsonSerializable(typeof(NuGetRepository))]
internal partial class NuGetAotContext : JsonSerializerContext;
