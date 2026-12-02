using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using WtSynth.Gui;

internal static partial class Program
{
    private static async Task SignedUpdateDownload(string root)
    {
        using var signer = RSA.Create(2048);
        string key = Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo());
        byte[] artifact = "WtSynth executable fixture"u8.ToArray();
        byte[] manifest = CreateUpdateManifest(signer, artifact);
        using var http = new HttpClient(new UpdateTestHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(UpdateFeed.ManifestName, StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(manifest) };
            Check(request.RequestUri.AbsoluteUri == FixtureUpdateUrl, "Uses the signed release asset URL");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(artifact) };
        }));
        var feed = new UpdateFeed(http, key);
        Check(await feed.CheckAsync(new Version(1, 2, 1, 0), default) == null, "Never offers a downgrade");
        Check(await feed.CheckAsync(new Version(1, 2, 0, 2), default) == null, "Never reinstalls the same revision");
        var release = await feed.CheckAsync(new Version(1, 2, 0, 0), default)
            ?? throw new InvalidOperationException("Expected a newer revision.");
        Check(release.DisplayVersion == "1.2.0-r2" && release.Notes == "更新说明", "Preserves the signed display version and release notes");
        string output = Path.Combine(root, "Portable WtSynth.exe");
        await feed.DownloadAsync(release, output, null, default);
        UpdateFeed.VerifyFile(output, release);
        Check(File.ReadAllBytes(output).SequenceEqual(artifact), "Verified download matches the exact released bytes");
    }

    private static async Task RejectInvalidUpdate(string root)
    {
        using var signer = RSA.Create(2048);
        using var otherSigner = RSA.Create(2048);
        string key = Convert.ToBase64String(signer.ExportSubjectPublicKeyInfo());
        byte[] artifact = "stable payload"u8.ToArray();
        ExpectInvalidUpdate<CryptographicException>(() => UpdateFeed.VerifyManifest(CreateUpdateManifest(otherSigner, artifact), key));
        ExpectInvalidUpdate<InvalidDataException>(() => UpdateFeed.VerifyManifest(
            CreateUpdateManifest(signer, artifact, "https://example.org/WtSynth.exe"), key));
        byte[] manifest = CreateUpdateManifest(signer, artifact);
        var release = UpdateFeed.VerifyManifest(manifest, key);
        var envelope = JsonSerializer.Deserialize<Dictionary<string, string>>(manifest)!;
        byte[] payload = Convert.FromBase64String(envelope["payload"]);
        payload[^1] ^= 1;
        envelope["payload"] = Convert.ToBase64String(payload);
        ExpectInvalidUpdate<CryptographicException>(() => UpdateFeed.VerifyManifest(JsonSerializer.SerializeToUtf8Bytes(envelope), key));

        byte[] tampered = (byte[])artifact.Clone();
        tampered[0] ^= 1;
        using var http = new HttpClient(new UpdateTestHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(tampered) }));
        try
        {
            await new UpdateFeed(http, key).DownloadAsync(release, Path.Combine(root, "candidate.exe"), null, default);
            throw new InvalidOperationException("A same-size tampered download was accepted.");
        }
        catch (InvalidDataException) { }
    }

    private const string FixtureUpdateUrl = UpdateFeed.ReleasesUrl + "/download/WT_Synth_V1.2.0-r2/WtSynth.exe";

    private static byte[] CreateUpdateManifest(RSA signer, byte[] artifact, string url = FixtureUpdateUrl)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = 1,
            version = "1.2.0-r2",
            fileVersion = "1.2.0.2",
            tag = "WT_Synth_V1.2.0-r2",
            url,
            size = artifact.Length,
            sha256 = Convert.ToHexString(SHA256.HashData(artifact)),
            notes = "更新说明"
        });
        return JsonSerializer.SerializeToUtf8Bytes(new
        {
            payload,
            signature = signer.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
        });
    }

    private static void ExpectInvalidUpdate<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private sealed class UpdateTestHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
