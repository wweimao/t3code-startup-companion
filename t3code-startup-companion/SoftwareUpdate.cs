using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

internal static class SoftwareUpdate
{
    internal const string VersionText = "1.6.1";
    const string Manifest = "windows-x64.json";
    static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
    static readonly Version Current = Version.Parse(VersionText);
    internal sealed record Release(string Version, string File, string Sha256);

    static string StagingRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "T3CodeStartupCompanion", "Updates");

    internal static string ValidateSource(string value)
    {
        value = value.Trim();
        if (value.Length == 0) return "";
        if (Path.IsPathFullyQualified(value)) return Path.GetFullPath(value);
        if (Uri.TryCreate(value.TrimEnd('/') + "/", UriKind.Absolute, out var uri) && uri.Scheme == "https"
            && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0) return uri.AbsoluteUri;
        throw new ArgumentException("请输入 HTTPS 目录地址，或本机/NAS 共享目录的完整路径。");
    }

    static string RequireValidSource(string root)
    {
        string normalized = ValidateSource(root);
        if (normalized.Length == 0) throw new ArgumentException("请先在设置里保存更新目录。");
        return normalized;
    }

    static async Task Copy(string root, string file, Stream output, long limit)
    {
        using var deadline = new System.Threading.CancellationTokenSource(TimeSpan.FromMinutes(5));
        var ct = deadline.Token;
        HttpResponseMessage? response = null;
        try
        {
            Stream input;
            if (root.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                response = await Client.GetAsync(new Uri(new Uri(root), file), HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();
                input = await response.Content.ReadAsStreamAsync(ct);
            }
            else input = new FileStream(Path.Combine(root, file), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, true);
            using (input)
            {
                byte[] bytes = new byte[65536];
                long total = 0;
                int n;
                while ((n = await input.ReadAsync(bytes.AsMemory(), ct)) != 0)
                {
                    total += n;
                    if (total > limit) throw new InvalidDataException("更新文件超出大小限制。");
                    await output.WriteAsync(bytes.AsMemory(0, n), ct);
                }
            }
        }
        finally { response?.Dispose(); }
    }

    static async Task<byte[]> Small(string root, string name, int limit)
    {
        using var output = new MemoryStream();
        await Copy(root, name, output, limit);
        return output.ToArray();
    }

    internal static Release? VerifyManifest(byte[] body, byte[] signature)
    {
        using var keyStream = typeof(SoftwareUpdate).Assembly.GetManifestResourceStream("Companion.UpdatePublicKey")
            ?? throw new InvalidDataException("更新密钥缺失。");
        using var keyText = new StreamReader(keyStream);
        using var rsa = RSA.Create();
        rsa.ImportFromPem(keyText.ReadToEnd());
        if (!rsa.VerifyData(body, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
            throw new InvalidDataException("更新说明签名不匹配。请勿安装。");
        var release = JsonSerializer.Deserialize<Release>(body, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (release is null || release.Version is null || release.File is null || release.Sha256 is null ||
            !Regex.IsMatch(release.Version, @"\A[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\z") ||
            !Version.TryParse(release.Version, out var latest) ||
            !Regex.IsMatch(release.File, @"\AT3CodeStartupCompanion-" + Regex.Escape(release.Version) + @"-Windows-x64-Setup\.exe\z") ||
            !Regex.IsMatch(release.Sha256, @"\A[0-9a-f]{64}\z"))
            throw new InvalidDataException("更新说明格式不正确。");
        return latest > Current ? release : null;
    }

    internal static async Task<Release?> Check(string root)
    {
        root = RequireValidSource(root);
        var body = await Small(root, Manifest, 16384);
        var sig = await Small(root, Manifest + ".sig", 1024);
        return VerifyManifest(body, sig);
    }

    internal static async Task<string> Stage(string root, Release release)
    {
        root = RequireValidSource(root);
        Directory.CreateDirectory(StagingRoot);
        string dir = Path.Combine(StagingRoot, "T3Companion-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, release.File);
        try
        {
            using (var fs = new FileStream(file, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, true))
            {
                await Copy(root, release.File, fs, 256L * 1024 * 1024);
                await fs.FlushAsync();
                fs.Position = 0;
                string hash = Convert.ToHexString(await SHA256.HashDataAsync(fs));
                if (!hash.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("安装包校验失败。请勿安装。");
            }
            return file;
        }
        catch { try { Directory.Delete(dir, true); } catch { } throw; }
    }

    internal static void CleanupStaleStaging()
    {
        var cutoff = DateTime.UtcNow.AddHours(-24);
        foreach (var parent in new[] { StagingRoot })
        {
            try
            {
                if (!Directory.Exists(parent)) continue;
                foreach (var dir in Directory.EnumerateDirectories(parent, "T3Companion-*"))
                {
                    try
                    {
                        if (Directory.GetLastWriteTimeUtc(dir) < cutoff)
                            Directory.Delete(dir, true);
                    }
                    catch { }
                }
            }
            catch { }
        }
    }

    internal static void RunInstaller(string file)
    {
        var info = new ProcessStartInfo(file) { UseShellExecute = false };
        info.ArgumentList.Add("/WAITFORCOMPANION");
        Process.Start(info)?.Dispose();
    }
}
