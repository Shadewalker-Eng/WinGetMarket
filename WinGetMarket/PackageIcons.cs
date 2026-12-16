using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WinGetMarket;

internal sealed class PackageIcons
{
    private const string Primary = "https://raw.githubusercontent.com/memstechtips/package-icons/main/";
    private const string Tools = "https://raw.githubusercontent.com/asleepcoding/winget-tools/master/";
    private static readonly HttpClient client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(10),
        DefaultRequestHeaders = { { "User-Agent", "WinGetMarket/1.0" } },
        MaxResponseContentBufferSize = 4_000_000
    };
    private readonly SemaphoreSlim downloads = new(4);
    private readonly Dictionary<string, byte[]> cache = new(StringComparer.OrdinalIgnoreCase);
    private record Entry(string Url, string? Hash = null);
    private sealed class Index : Dictionary<string, Entry>
    {
        public Index() : base(StringComparer.OrdinalIgnoreCase) { }
    }
    private Lazy<Task<Index>>[] sources = [];
    private readonly HashSet<string> checkedIds = new(StringComparer.OrdinalIgnoreCase);
    private DateTime nextCheck;

    public void Invalidate() => nextCheck = DateTime.MinValue;
    public byte[]? Local(string id) => cache.GetValueOrDefault(id);

    private static async Task<Index> ReadIndex(string url, Action<JsonElement, Index> parse)
    {
        var result = new Index();
        try
        {
            var bytes = await client.GetByteArrayAsync(url).ConfigureAwait(false);
            using var document = JsonDocument.Parse(bytes);
            parse(document.RootElement, result);
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
        return result;
    }

    private static void ReadManifest(JsonElement root, Index result)
    {
        foreach (var item in root.GetProperty("icons").EnumerateObject())
        {
            if (!Regex.IsMatch(item.Name, @"^(external|windows)/[a-zA-Z0-9._+-]+\.png$")) continue;
            var entry = new Entry(Primary + "icons/" + item.Name, item.Value.GetProperty("sha256").GetString());
            result.TryAdd(Path.GetFileNameWithoutExtension(item.Name), entry);
            foreach (var key in new[] { "winget", "appx" })
                if (item.Value.TryGetProperty(key, out var ids) && ids.ValueKind == JsonValueKind.Array)
                    foreach (var id in ids.EnumerateArray())
                        if (id.GetString() is string alias) result.TryAdd(alias, entry);
        }
    }

    private static void ReadTree(JsonElement root, Index result)
    {
        foreach (var item in root.GetProperty("tree").EnumerateArray())
        {
            var path = item.GetProperty("path").GetString()!;
            var parts = path.Split('/');
            if (parts.Length == 3 && parts[0] == "winget-app-icons" && parts[2] == "app-icon.ico"
                && Regex.IsMatch(parts[1], @"^[a-zA-Z0-9._+-]+$"))
                result[parts[1]] = new Entry(Tools + path);
        }
    }

    private static void ReadCommunity(JsonElement root, Index result)
    {
        foreach (var item in root.GetProperty("packages").EnumerateObject())
        {
            if (!item.Value.TryGetProperty("icon", out var icon) || icon.ValueKind != JsonValueKind.String ||
                !Uri.TryCreate(icon.GetString(), UriKind.Absolute, out var uri) ||
                uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0) continue;
            if (uri.Host is "community.chocolatey.org" or "i.postimg.cc" or "vovsoft.com" or
                "i.imgur.com" or "upload.wikimedia.org" or "raw.githubusercontent.com" or
                "i.ibb.co" or "resources.jetbrains.com" or "projects.eclipse.org")
                result[item.Name] = new Entry(uri.AbsoluteUri);
        }
    }

    private static bool Matches(byte[]? data, string hash) => data != null &&
        Convert.ToHexString(SHA256.HashData(data)).Equals(hash, StringComparison.OrdinalIgnoreCase);

    private static bool IsImage(ReadOnlySpan<byte> data) => data.Length > 22 &&
        (data.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
         data.StartsWith(new byte[] { 0, 0, 1, 0 }) || data.StartsWith(new byte[] { 255, 216, 255 }));

    // Multi-resolution ICO files may contain frames Windows cannot decode together.
    // Prefer a standalone PNG frame close to the 96px decode size.
    private static byte[] PreferredFrame(byte[] data)
    {
        if (!data.AsSpan().StartsWith(new byte[] { 0, 0, 1, 0 })) return data;
        int count = BitConverter.ToUInt16(data, 4);
        int best = int.MaxValue, start = 0, size = 0, directory = 0;
        for (int i = 0; i < count && i < (data.Length - 6) / 16; i++)
        {
            int pos = 6 + 16 * i;
            int length = BitConverter.ToInt32(data, pos + 8);
            int offset = BitConverter.ToInt32(data, pos + 12);
            if (length < 24 || offset < 0 || offset > data.Length - length) continue;
            var frame = data.AsSpan(offset, length);
            bool png = frame.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
            int width = data[pos] == 0 ? 256 : data[pos];
            int score = width >= 96 ? width - 96 : 512 - width;
            if (!png)
            {
                if (length < 40 || BitConverter.ToInt32(frame) != 40 || length < 40 + width * width) continue;
                score += 1024;
            }
            if (score < best) (best, start, size, directory) = (score, offset, length, png ? 0 : pos);
        }
        if (size == 0) return data;
        if (directory == 0) return data.AsSpan(start, size).ToArray();
        // Rebuild a one-frame ICO so malformed sibling entries cannot break decoding.
        var single = new byte[22 + size];
        single[2] = single[4] = 1;
        Array.Copy(data, directory, single, 6, 12);
        single[18] = 22;
        Array.Copy(data, start, single, 22, size);
        return single;
    }

    // Share each index across cards, requesting fallbacks only for missing or broken icons.
    public async Task<byte[]?> UpdateAsync(string id, CancellationToken token)
    {
        if (DateTime.UtcNow >= nextCheck)
        {
            nextCheck = DateTime.UtcNow.AddMinutes(15);
            checkedIds.Clear();
            sources = [
                new(() => ReadIndex(Primary + "manifest.json", ReadManifest)),
                new(() => ReadIndex("https://api.github.com/repos/asleepcoding/winget-tools/git/trees/master?recursive=1", ReadTree)),
                new(() => ReadIndex(Tools + "unigetui/winget-database.json", ReadCommunity))
            ];
        }
        if (checkedIds.Contains(id)) return null;
        foreach (var source in sources)
        {
            var entries = await source.Value.WaitAsync(token);
            if (!entries.TryGetValue(id, out var entry)) continue;
            if (entry.Hash != null && Matches(Local(id), entry.Hash)) return null;
            await downloads.WaitAsync(token);
            try
            {
                var data = await client.GetByteArrayAsync(entry.Url, token);
                token.ThrowIfCancellationRequested();
                if (!IsImage(data) || (entry.Hash != null && !Matches(data, entry.Hash))) continue;
                data = PreferredFrame(data);
                checkedIds.Add(id);
                if (Local(id) is byte[] current && data.AsSpan().SequenceEqual(current)) return null;
                return cache[id] = data;
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            finally { downloads.Release(); }
        }
        return null;
    }
}
