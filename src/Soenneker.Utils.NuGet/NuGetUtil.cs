using Microsoft.Extensions.Logging;
using NuGet.Versioning;
using Soenneker.Extensions.Enumerable;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Soenneker.Extensions.String;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.NuGet.Client.Abstract;
using Soenneker.Utils.NuGet.Abstract;
using Soenneker.Utils.NuGet.Responses;
using Soenneker.Utils.NuGet.Responses.Catalog;
using Soenneker.Utils.NuGet.Responses.Catalog.Partials;
using Soenneker.Utils.NuGet.Responses.Partials;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Soenneker.Utils.NuGet;

public sealed partial class NuGetUtil : INuGetUtil
{
    private readonly ILogger<NuGetUtil> _logger;
    private readonly INuGetClient _nuGetClient;

    private readonly ConcurrentDictionary<(string Source, string Service), string> _sourceIndexDict = new();

    private const string _searchQueryService = "SearchQueryService";
    private const string _packageBaseAddressService = "PackageBaseAddress/3.0.0";
    private const string _packagePublishService = "PackagePublish/2.0.0";
    private const string _registrationService = "RegistrationsBaseUrl";

    /// <summary>
    /// The nu get api index uri.
    /// </summary>
    public const string NuGetApiIndexUri = "https://api.nuget.org/v3/index.json";

    private readonly ConcurrentDictionary<(string Source, string PackageName, string Version), KeyValuePair<string, string>[]> _dependencyCache =
        new(SourcePackageVersionKeyComparer.Instance);

    public NuGetUtil(ILogger<NuGetUtil> logger, INuGetClient nuGetClient)
    {
        _logger = logger;
        _nuGetClient = nuGetClient;
    }

    public async ValueTask<NuGetSearchResponse?> Search(string packageName, string source = NuGetApiIndexUri, CancellationToken cancellationToken = default)
    {
        HttpClient client = await _nuGetClient.Get(cancellationToken)
                                              .NoSync();

        string baseUri = await GetServiceUri(_searchQueryService, source, cancellationToken)
            .NoSync();

        string query = Uri.EscapeDataString(packageName.ToLowerInvariantFast());
        var uri = $"{baseUri}?q={query}&prerelease=true&semVerLevel=2.0.0";

        return await TryGetResponse(client, uri, LibraryJsonContext.Default.NuGetSearchResponse, cancellationToken)
                           .NoSync();
    }

    public async ValueTask<NuGetIndexResponse> GetIndex(string source = NuGetApiIndexUri, CancellationToken cancellationToken = default)
    {
        HttpClient client = await _nuGetClient.Get(cancellationToken)
                                              .NoSync();

        NuGetIndexResponse? response = await TryGetResponse(client, source, LibraryJsonContext.Default.NuGetIndexResponse, cancellationToken)
                                                   .NoSync();

        if (response == null || response.Resources.IsNullOrEmpty())
            throw new InvalidOperationException("Index is not properly formatted or empty");

        return response;
    }

    /// <summary>
    /// Reads a NuGet service-index resource URL from a package source.
    /// </summary>
    /// <param name="service">The NuGet resource type.</param>
    /// <param name="source">The NuGet package-source URL.</param>
    /// <param name="cancellationToken">Signals that the operation should stop.</param>
    /// <returns>The resolved service URL.</returns>
    public async ValueTask<string> GetServiceFromSource(string service, string source = NuGetApiIndexUri, CancellationToken cancellationToken = default)
    {
        NuGetIndexResponse index = await GetIndex(source, cancellationToken)
            .NoSync();

        foreach (NuGetResourceResponse resource in index.Resources!)
        {
            if (resource.Type != service)
                continue;

            if (resource.Id.IsNullOrEmpty())
                continue;

            return resource.Id;
        }

        throw new InvalidOperationException($"Could not find the service ({service}) from index ({source})");
    }

    public ValueTask<string> GetServiceUri(string service, string source = NuGetApiIndexUri, CancellationToken cancellationToken = default)
    {
        var key = (source, service);

        if (_sourceIndexDict.TryGetValue(key, out string? index))
            return ValueTask.FromResult(index);

        return ResolveServiceUri(service, source, cancellationToken);
    }

    private async ValueTask<string> ResolveServiceUri(string service, string source, CancellationToken cancellationToken)
    {
        string index = await GetServiceFromSource(service, source, cancellationToken)
            .NoSync();

        _sourceIndexDict.TryAdd((source, service), index);

        return index;
    }

    public async ValueTask<string?> GetCatalogUri(string packageName, string version, string source = NuGetApiIndexUri,
        CancellationToken cancellationToken = default)
    {
        string registrationUri = await GetServiceUri(_registrationService, source, cancellationToken)
            .NoSync();

        HttpClient client = await _nuGetClient.Get(cancellationToken)
                                              .NoSync();

        var packageRegistrationUri = $"{registrationUri}{packageName.ToLowerInvariantFast()}/{version.ToLowerInvariantFast()}.json";

        NuGetRegistrationResponse? registrationResponse = await TryGetResponse(client, packageRegistrationUri, LibraryJsonContext.Default.NuGetRegistrationResponse, cancellationToken)
                                                                .NoSync();

        return registrationResponse?.CatalogEntry;
    }

    public async ValueTask<NuGetPackageVersionsResponse?> GetAllVersions(string packageName, string source = NuGetApiIndexUri,
        CancellationToken cancellationToken = default)
    {
        if (_logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation("Getting all versions of package ({package})...", packageName);

        HttpClient client = await _nuGetClient.Get(cancellationToken)
                                              .NoSync();

        string packageBaseAddress = await GetServiceUri(_packageBaseAddressService, source, cancellationToken)
            .NoSync();

        var packageUrl = $"{packageBaseAddress}{packageName.ToLowerInvariantFast()}/index.json";

        return await TryGetResponse(client, packageUrl, LibraryJsonContext.Default.NuGetPackageVersionsResponse, cancellationToken)
                           .NoSync();
    }

    private async ValueTask<List<NuGetPackageVersionResponse>?> GetListedVersions(string packageName, string source, CancellationToken cancellationToken)
    {
        if (_logger.IsEnabled(LogLevel.Information))
            _logger.LogInformation("Getting all LISTED versions of package ({package})...", packageName);

        NuGetSearchResponse? searchResult = await Search(packageName, source, cancellationToken)
            .NoSync();

        List<NuGetPackageVersionResponse>? nuGetVersions = null;
        List<NuGetDataResponse>? data = searchResult?.Data;

        if (data is not null)
        {
            for (var i = 0; i < data.Count; i++)
            {
                NuGetDataResponse candidate = data[i];
                if (!string.Equals(candidate.PackageId, packageName, StringComparison.OrdinalIgnoreCase))
                    continue;

                nuGetVersions = candidate.Versions;
                break;
            }
        }

        return nuGetVersions;
    }

    public async ValueTask<List<string>> GetAllListedVersions(string packageName, bool sortByDescending = false, string source = NuGetApiIndexUri,
        CancellationToken cancellationToken = default)
    {
        List<NuGetPackageVersionResponse>? nuGetVersions = await GetListedVersions(packageName, source, cancellationToken).NoSync();
        if (nuGetVersions.IsNullOrEmpty())
            return [];

        var result = new List<string>(nuGetVersions.Count);
        for (var i = 0; i < nuGetVersions.Count; i++)
        {
            string? versionNumber = nuGetVersions[i].VersionNumber;
            if (versionNumber.HasContent())
                result.Add(versionNumber);
        }

        if (sortByDescending)
            result = OrderVersions(result);

        return result;
    }

    public async ValueTask<string?> GetLatestListedVersion(string packageName, string source = NuGetApiIndexUri, CancellationToken cancellationToken = default)
    {
        List<NuGetPackageVersionResponse>? versions = await GetListedVersions(packageName, source, cancellationToken).NoSync();
        if (versions is null)
            return null;

        NuGetVersion? latest = null;
        string? result = null;
        foreach (NuGetPackageVersionResponse entry in versions)
        {
            string? version = entry.VersionNumber;
            if (!version.HasContent())
                continue;

            NuGetVersion parsed = NuGetVersion.Parse(version);
            if (!parsed.IsPrerelease && (latest is null || parsed.CompareTo(latest) > 0))
            {
                latest = parsed;
                result = version;
            }
        }

        return result;
    }

    public ValueTask<List<KeyValuePair<string, string>>> GetTransitiveDependencies(string packageName, string version, string source = NuGetApiIndexUri,
        CancellationToken cancellationToken = default)
    {
        // The cache compares ASCII keys case-insensitively. Normalize other inputs on the slow path.
        if (packageName is not null && version is not null && source is not null &&
            System.Text.Ascii.IsValid(packageName) && System.Text.Ascii.IsValid(version) &&
            _dependencyCache.TryGetValue((source, packageName, version), out KeyValuePair<string, string>[]? cached))
            return ValueTask.FromResult(new List<KeyValuePair<string, string>>(cached));

        return ResolveDependencies(packageName!, version!, source!, cancellationToken);
    }

    private async ValueTask<List<KeyValuePair<string, string>>> ResolveDependencies(string packageName, string version, string source,
        CancellationToken cancellationToken)
    {
        packageName = packageName.ToLowerInvariantFast();
        version = version.ToLowerInvariantFast();

        // Keep keys after dequeue so cycles and repeated dependencies are skipped.
        var queued = new HashSet<(string PackageName, string Version)>(PackageVersionKeyComparer.Instance);
        var seenDependencies = new HashSet<KeyValuePair<string, string>>(DependencyPairComparer.Instance);
        var dependencies = new List<KeyValuePair<string, string>>();
        var toProcess = new Queue<(string Id, string Version)>();
        toProcess.Enqueue((packageName, version));
        queued.Add((packageName, version));

        HttpClient httpClient = await _nuGetClient.Get(cancellationToken)
                                                  .NoSync();

        while (toProcess.Count > 0)
        {
            (string currentId, string currentVersion) = toProcess.Dequeue();

            // Skip if already processed and cached
            if (_dependencyCache.TryGetValue((source, currentId, currentVersion), out KeyValuePair<string, string>[]? cachedInnerDependencies))
            {
                foreach (KeyValuePair<string, string> cachedDependency in cachedInnerDependencies)
                {
                    if (seenDependencies.Add(cachedDependency))
                        dependencies.Add(cachedDependency);
                }

                continue;
            }

            string? catalogUri = await GetCatalogUri(currentId, currentVersion, source, cancellationToken)
                .NoSync();

            if (catalogUri == null)
            {
                continue;
            }

            NuGetCatalogResponse? packageMetadata = await TryGetResponse(httpClient, catalogUri, LibraryJsonContext.Default.NuGetCatalogResponse, cancellationToken)
                                                                    .NoSync();

            if (packageMetadata?.DependencyGroups == null)
                continue;

            foreach (NuGetDependencyGroup group in packageMetadata.DependencyGroups)
            {
                if (group.Dependencies == null)
                    continue;

                foreach (NuGetDependency dependency in group.Dependencies)
                {
                    if (string.IsNullOrWhiteSpace(dependency.DependencyId) || string.IsNullOrWhiteSpace(dependency.Range))
                        continue;

                    string dependencyVersion = ExtractVersionFromRange(dependency.Range);

                    if (dependencyVersion.IsNullOrEmpty())
                        continue;

                    var dependencyPair = new KeyValuePair<string, string>(dependency.DependencyId, dependencyVersion);

                    if (seenDependencies.Add(dependencyPair))
                        dependencies.Add(dependencyPair);

                    var dependencyKey = (dependency.DependencyId, dependencyVersion);

                    if (queued.Add(dependencyKey))
                        toProcess.Enqueue(dependencyKey);
                }
            }

        }

        // Cache the final dependencies for the requested package/version
        _dependencyCache[(source, packageName, version)] = dependencies.ToArray();

        return dependencies;
    }

    public async ValueTask<List<NuGetDataResponse>> GetAllPackages(string owner, string source = NuGetApiIndexUri,
        CancellationToken cancellationToken = default)
    {
        var allPackages = new List<NuGetDataResponse>();
        await ReadOwnerPackages(owner, source, allPackages, cancellationToken).NoSync();
        return allPackages;
    }

    public ValueTask<int> GetTotalDownloads(string owner, string source = NuGetApiIndexUri, CancellationToken cancellationToken = default) =>
        ReadOwnerPackages(owner, source, null, cancellationToken);

    private async ValueTask<int> ReadOwnerPackages(string owner, string source, List<NuGetDataResponse>? packages, CancellationToken cancellationToken)
    {
        // For totals, release each page as we go instead of retaining every version of every package.
        int totalDownloads = 0;
        var skip = 0;
        const int take = 100;

        HttpClient client = await _nuGetClient.Get(cancellationToken)
                                              .NoSync();

        string baseUri = await GetServiceUri(_searchQueryService, source, cancellationToken)
            .NoSync();

        string query = Uri.EscapeDataString(owner);
        while (true)
        {
            var searchUrl = $"{baseUri}?q={query}&take={take}&skip={skip}";

            NuGetSearchResponse? altResponse = await TryGetResponse(client, searchUrl, LibraryJsonContext.Default.NuGetSearchResponse, cancellationToken)
                                                           .NoSync();

            if (altResponse == null || !altResponse.Data.Populated())
                break;

            foreach (NuGetDataResponse data in altResponse.Data)
            {
                if (data.Owners is null || !HasOwner(data.Owners, owner))
                    continue;

                if (packages is not null)
                    packages.Add(data);
                else if (data.Versions.Populated())
                {
                    foreach (NuGetPackageVersionResponse version in data.Versions)
                        totalDownloads += version.Downloads;
                }
                else
                    totalDownloads += data.TotalDownloads;
            }

            if (altResponse.Data.Count < take)
                break; // No more results to paginate through

            skip += take; // Move to the next page
        }

        return totalDownloads;
    }

    private static bool HasOwner(List<string> owners, string owner)
    {
        foreach (string candidate in owners)
        {
            if (string.Equals(candidate, owner, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private async ValueTask<T?> TryGetResponse<T>(HttpClient client, string uri, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken)
    {
        try
        {
            using HttpResponseMessage response = await client.GetAsync(uri, cancellationToken).NoSync();
            if (!response.IsSuccessStatusCode)
            {
                if (_logger.IsEnabled(LogLevel.Error))
                    _logger.LogError("HTTP request ({uri}) returned a non-successful status code ({statusCode})", uri, response.StatusCode);
                return default;
            }

            return await response.Content.ReadFromJsonAsync(typeInfo, cancellationToken).NoSync();
        }
        catch (OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Warning))
                _logger.LogWarning("HTTP request to {uri} was canceled.", uri);
            return default;
        }
        catch (Exception ex)
        {
            if (_logger.IsEnabled(LogLevel.Error))
                _logger.LogError(ex, "Exception occurred while sending HTTP request or reading response.");
            return default;
        }
    }

    private static string ExtractVersionFromRange(string range)
    {
        foreach (ValueMatch match in VersionExtractionRegex().EnumerateMatches(range))
            return range.Substring(match.Index + 1, match.Length - 1);

        return string.Empty;
    }

    private static List<string> OrderVersions(List<string> input)
    {
        if (input.Count < 2)
            return input;

        var keys = ArrayPool<(NuGetVersion Version, string Text)>.Shared.Rent(input.Count);
        try
        {
            Span<string> versions = CollectionsMarshal.AsSpan(input);
            bool ascending = true;
            bool descending = true;
            for (var i = 0; i < versions.Length; i++)
            {
                NuGetVersion version = NuGetVersion.Parse(versions[i]);
                keys[i] = (version, versions[i]);
                if (i > 0 && (ascending || descending))
                {
                    int order = keys[i - 1].Version.CompareTo(version);
                    ascending &= order < 0;
                    descending &= order >= 0;
                }
            }

            // Reverse only strictly increasing feeds so versions with equal precedence keep their original order.
            if (ascending)
                versions.Reverse();
            else if (!descending)
            {
                int[]? rented = null;
                Span<int> indices = versions.Length <= 256 ? stackalloc int[versions.Length] :
                    (rented = ArrayPool<int>.Shared.Rent(versions.Length)).AsSpan(0, versions.Length);
                try
                {
                    for (var i = 0; i < indices.Length; i++)
                        indices[i] = i;
                    indices.Sort(new VersionIndexComparer(keys));
                    for (var i = 0; i < versions.Length; i++)
                        versions[i] = keys[indices[i]].Text;
                }
                finally
                {
                    if (rented is not null)
                        ArrayPool<int>.Shared.Return(rented);
                }
            }

            return input;
        }
        finally
        {
            ArrayPool<(NuGetVersion Version, string Text)>.Shared.Return(keys, clearArray: true);
        }
    }

    [GeneratedRegex(@"\[(\d+\.\d+\.\d+)")]
    private static partial Regex VersionExtractionRegex();
}
