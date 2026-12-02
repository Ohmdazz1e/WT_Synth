using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WtSynth.Gui;

internal sealed record UpdateRelease(
    string DisplayVersion, Version FileVersion, Uri DownloadUrl, long Size,
    byte[] Sha256, string Notes, byte[] Envelope);

internal sealed class UpdateFeed(HttpClient http, string publicKey)
{
    public const string ReleasesUrl = "https://github.com/Ohmdazz1e/WT_Synth/releases";
    public const string ManifestName = "wtsynth-update.json";
    public const int MaxManifestBytes = 128 * 1024;
    public const long MaxExeBytes = 128L * 1024 * 1024;
    private static readonly Uri LatestManifest = new($"{ReleasesUrl}/latest/download/{ManifestName}");

    public async Task<UpdateRelease?> CheckAsync(Version currentVersion, CancellationToken ct)
    {
        using var response = await http.GetAsync(LatestManifest, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new HttpRequestException("The official release has no update manifest.", null, response.StatusCode);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        await CopyAsync(input, buffer, MaxManifestBytes, null, null, ct);
        var release = VerifyManifest(buffer.ToArray(), publicKey);
        return release.FileVersion > currentVersion ? release : null;
    }

    public async Task DownloadAsync(UpdateRelease release, string path, IProgress<long>? progress, CancellationToken ct)
    {
        using var response = await http.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is long length && length != release.Size)
            throw new InvalidDataException("Unexpected update size.");

        await using var input = await response.Content.ReadAsStreamAsync(ct);
        await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long copied = await CopyAsync(input, output, release.Size, hash, progress, ct);
        if (copied != release.Size || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), release.Sha256))
            throw new InvalidDataException("The downloaded update does not match the signed manifest.");
        await output.FlushAsync(ct);
    }

    public static UpdateRelease VerifyManifest(byte[] envelope, string publicKey)
    {
        if (envelope.Length > MaxManifestBytes)
            throw new InvalidDataException("The update manifest is too large.");

        using var outer = JsonDocument.Parse(envelope);
        byte[] payload = outer.RootElement.GetProperty("payload").GetBytesFromBase64();
        byte[] signature = outer.RootElement.GetProperty("signature").GetBytesFromBase64();
        using var rsa = RSA.Create();
        byte[] key = Convert.FromBase64String(publicKey);
        rsa.ImportSubjectPublicKeyInfo(key, out int read);
        if (read != key.Length || rsa.KeySize < 2048 ||
            !rsa.VerifyData(payload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new CryptographicException("The update manifest signature is invalid.");

        using var inner = JsonDocument.Parse(payload);
        var data = inner.RootElement;
        string version = data.GetProperty("version").GetString() ?? "";
        string tag = data.GetProperty("tag").GetString() ?? "";
        string fileVersion = data.GetProperty("fileVersion").GetString() ?? "";
        string url = data.GetProperty("url").GetString() ?? "";
        long size = data.GetProperty("size").GetInt64();
        byte[] hash = Convert.FromHexString(data.GetProperty("sha256").GetString() ?? "");
        string notes = data.GetProperty("notes").GetString() ?? "";
        string expectedUrl = $"{ReleasesUrl}/download/{tag}/WtSynth.exe";

        if (data.GetProperty("schema").GetInt32() != 1 ||
            !Regex.IsMatch(version, @"\A[0-9]+\.[0-9]+\.[0-9]+(?:-r[1-9][0-9]*)?\z") ||
            (tag != $"WT_Synth_V{version}" && tag != $"v{version}") ||
            !Version.TryParse(fileVersion, out Version? parsed) || parsed.Revision < 0 ||
            size is <= 0 or > MaxExeBytes || hash.Length != 32 || url != expectedUrl)
            throw new InvalidDataException("The signed update metadata is invalid.");

        string expectedVersion = parsed.ToString(3) + (parsed.Revision == 0 ? "" : $"-r{parsed.Revision}");
        if (version != expectedVersion)
            throw new InvalidDataException("The update version does not match its file version.");

        return new UpdateRelease(version, parsed, new Uri(url), size, hash, notes, envelope);
    }

    public static void VerifyFile(string path, UpdateRelease release)
    {
        using var file = File.OpenRead(path);
        if (file.Length != release.Size || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(file), release.Sha256))
            throw new InvalidDataException("The staged update does not match the signed manifest.");
    }

    private static async Task<long> CopyAsync(Stream input, Stream output, long limit, IncrementalHash? hash,
        IProgress<long>? progress, CancellationToken ct)
    {
        byte[] buffer = new byte[65536];
        long total = 0;
        int count;
        while ((count = await input.ReadAsync(buffer.AsMemory(), ct)) != 0)
        {
            total += count;
            if (total > limit)
                throw new InvalidDataException("The update response exceeds its expected size.");
            await output.WriteAsync(buffer.AsMemory(0, count), ct);
            hash?.AppendData(buffer, 0, count);
            progress?.Report(total);
        }
        return total;
    }
}
