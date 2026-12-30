using System.Net.Http.Headers;
using System.Text.Json;
using octo_fiesta.Models.Subsonic;

namespace octo_fiesta.Services.Local;

public partial class LocalLibraryService
{
    // One shared download root corresponds to one Navidrome library. A provider
    // override outside that root has no known library-relative path.
    private string? LibraryRelativePath(string? localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath) || _subsonicSettings.NavidromeLibraryId <= 0)
            return null;

        var relative = Path.GetRelativePath(_downloadDirectory, localPath).Replace(Path.DirectorySeparatorChar, '/');
        return Path.IsPathRooted(relative) || relative is "." or ".." || relative.StartsWith("../", StringComparison.Ordinal)
            ? null : relative;
    }

    private async Task<(bool Available, string? Id)> LookupNavidromeTrackAsync(string? localPath)
    {
        if (!_subsonicSettings.NavidromeEnhancedIndexing ||
            string.IsNullOrWhiteSpace(_subsonicSettings.NavidromeApiToken) ||
            LibraryRelativePath(localPath) is not { } path)
            return (false, null);

        var library = _subsonicSettings.NavidromeLibraryId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var url = $"{_subsonicSettings.Url!.TrimEnd('/')}/api/v1/tracks?limit=2&include=file.path,library" +
                  $"&filter=library.id:eq:{library}&filter=file.path:eq:{Uri.EscapeDataString(path)}";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _subsonicSettings.NavidromeApiToken.Trim());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var response = await _httpClient.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
                return (false, null);

            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token), cancellationToken: timeout.Token);
            var items = doc.RootElement.GetProperty("items");
            if (items.GetArrayLength() != 1 ||
                (doc.RootElement.TryGetProperty("total", out var total) && total.GetInt32() != 1))
                return (true, null);

            var item = items[0];
            if (item.GetProperty("library").GetProperty("id").ToString() != library ||
                item.GetProperty("file").GetProperty("path").GetString() != path)
                return (true, null);

            var id = item.GetProperty("id").GetString();
            return (true, string.IsNullOrWhiteSpace(id) ? null : id);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException
                                   or KeyNotFoundException or InvalidOperationException or FormatException or IOException)
        {
            _logger.LogDebug("Navidrome track lookup unavailable, using Subsonic matching");
            return (false, null);
        }
    }

    private readonly object _batchLock = new();
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private readonly HashSet<string?> _pendingFolders = new(StringComparer.Ordinal);
    private Task<bool>? _pendingBatch;

    private Task<bool> QueueNavidromeScanAsync(string? localPath, SubsonicCredentials credentials)
    {
        var relative = LibraryRelativePath(localPath);
        var separator = relative?.LastIndexOf('/') ?? -1;
        var folder = separator > 0 ? relative![..separator] : null;
        // Navidrome 0.66 uses SQL LIKE for descendants. Wildcards can cause
        // unrelated folders to be marked missing. Fall back to a normal quick scan.
        if (folder != null && (folder.IndexOfAny(['%', '_', '\\']) >= 0 || folder.Trim() != folder))
            folder = null;

        lock (_batchLock)
        {
            _pendingFolders.Add(folder);
            return _pendingBatch ??= RunNavidromeBatchAsync(credentials);
        }
    }

    // Collect a burst of album downloads and serialize batches. A file saved
    // during a running scan needs a new scan, even if its folder is the same.
    private async Task<bool> RunNavidromeBatchAsync(SubsonicCredentials credentials)
    {
        await Task.Delay(250);
        await _scanGate.WaitAsync();
        try
        {
            string targets;
            lock (_batchLock)
            {
                targets = _pendingFolders.Contains(null) ? "" : string.Concat(_pendingFolders.Select(folder =>
                    $"&target={_subsonicSettings.NavidromeLibraryId}:{Uri.EscapeDataString(folder!)}"));
                _pendingFolders.Clear();
                _pendingBatch = null;
            }

            if ((await GetScanStatusAsync())?.Scanning == true)
                await WaitForScanToFinishAsync(CancellationToken.None);

            var url = $"{_subsonicSettings.Url}/rest/startScan?f=json{BuildAuthQuery(credentials)}";
            // Keep the request line below common proxy limits. One ordinary
            // quick scan covers every pending folder if targeting is unavailable.
            var targeted = targets.Length > 0 && url.Length + targets.Length < 7500 &&
                           await StartScanAsync(url + targets);
            if (!targeted && !await StartScanAsync(url))
                return false;
            await WaitForScanToFinishAsync(CancellationToken.None);
            return true;
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private async Task<bool> StartScanAsync(string url)
    {
        try
        {
            using var response = await _httpClient.GetAsync(url);
            if (!response.IsSuccessStatusCode)
                return false;

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
            return doc.RootElement.GetProperty("subsonic-response").GetProperty("status").GetString() == "ok";
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException
                                   or KeyNotFoundException or InvalidOperationException or IOException)
        {
            _logger.LogWarning("Could not start Navidrome scan");
            return false;
        }
    }
}
