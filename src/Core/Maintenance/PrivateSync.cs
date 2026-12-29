using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Generators;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NetworkManager.Core.Configuration;
using NetworkManager.Core.Recovery;
using static NetworkManager.Core.Configuration.Model;

namespace NetworkManager.Core.Maintenance;

public sealed partial record PrivateGroup(string Id, string Name, [property:System.Text.Json.Serialization.JsonRequired] bool Enabled, string[] Ips, string[] Domains, string[] Processes, string Note = "")
{
    [System.Text.Json.Serialization.JsonIgnore] public Direct Rule => new(Id, Ips, Domains, Processes, Enabled);
    public override string ToString() => "[private group]";
}
public static class PrivateSync
{
    public const int Limit = 2_000_000;
    static readonly SemaphoreSlim Slot = new(1);
    static readonly UTF8Encoding Utf8 = new(false, true);
    static readonly byte[] Magic = "CCN-WIN-1"u8.ToArray(), Aad = "windows-private-config.enc/v1"u8.ToArray();
    internal static void Password(string password, string confirmation)
    {
        Need(password == confirmation && password.Trim().EnumerateRunes().Count() >= 12 && password.EnumerateRunes().Count() <= 256, "密码不匹配或长度不符");
    }
    static byte[] Transform(string password, byte[] data, bool seal)
    {
        Password(password, password);
        Need(data.Length is > 0 and <= Limit);
        if (!seal) Need(data.Length > 53 && data.AsSpan(0, 9).SequenceEqual(Magic));
        Need(Slot.Wait(0), "另一份私人配置正在处理");
        byte[]? key = null, pass = null;
        try
        {
            var envelope = seal ? new byte[53 + data.Length] : data;
            if (seal) { Magic.CopyTo(envelope, 0); RandomNumberGenerator.Fill(envelope.AsSpan(9, 28)); }
            pass = Utf8.GetBytes(password);
            key = SCrypt.Generate(pass, envelope[9..25], 131072, 8, 1, 32);
            using var aes = new AesGcm(key, 16);
            var nonce = envelope.AsSpan(25, 12); var tag = envelope.AsSpan(37, 16); var cipher = envelope.AsSpan(53);
            if (seal) { aes.Encrypt(nonce, data, cipher, tag, Aad); return envelope; }
            var plain = new byte[cipher.Length];
            aes.Decrypt(nonce, cipher, tag, plain, Aad);
            return plain;
        }
        finally
        {
            if (pass != null) CryptographicOperations.ZeroMemory(pass);
            if (key != null) CryptographicOperations.ZeroMemory(key);
            Slot.Release();
        }
    }
    static void Validate(PrivateGroup[] groups, bool allowEmpty = false)
    {
        Need((allowEmpty ? groups.Length is >= 0 and <= 30 : groups.Length is > 0 and <= 30));
        foreach (var g in groups)
        {
            Need(Clean(g.Name, 60) && g.Note.Length <= 240 && !g.Note.Any(c => char.IsControl(c) && c != '\n'));
            Need(Networks.Temporary([g.Rule with { Enabled = true }]) != null);
        }
        if (groups.Length > 0) Networks.Temporary(groups.Select(g => g.Rule).ToArray());
    }
    public static string DumpPlain(PrivateGroup[] groups)
    {
        Validate(groups, allowEmpty: true);
        var json = JsonSerializer.Serialize(new
        {
            version = 1,
            groups = groups.Select(g =>
                new { id = g.Id, name = g.Name, enabled = g.Enabled, ips = g.Ips, domains = g.Domains, processes = g.Processes, note = g.Note })
        }, new JsonSerializerOptions { WriteIndented = true });
        Need(Encoding.UTF8.GetByteCount(json) <= Limit);
        return json;
    }
    public static PrivateGroup[] ParsePlain(string json)
    {
        Need(json.Length is > 0 and <= Limit);
        var doc = Files.Json(Encoding.UTF8.GetBytes(json));
        Need(doc["version"]?.GetValue<int>() == 1);
        var groups = doc.Rows("groups").Select(g => new PrivateGroup(g.Str("id"), g.Str("name"), g["enabled"]!.GetValue<bool>(),
            g.Strings("ips"), g.Strings("domains"), g.Strings("processes"), g.Str("note"))).ToArray();
        Validate(groups, allowEmpty: true);
        return groups;
    }
    public static string Seal(PrivateGroup[] groups, string password, string confirmation)
    {
        Password(password, confirmation);
        Validate(groups);
        var data = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            groups = groups.Select(g =>
            new { id = g.Id, name = g.Name, enabled = g.Enabled, ips = g.Ips, domains = g.Domains, processes = g.Processes, note = g.Note })
        });
        try
        {
            var encoded = Convert.ToBase64String(Transform(password, data, true));
            Need(encoded.Length <= Limit);
            return encoded;
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }
    public static PrivateGroup[] Open(string encoded, string password)
    {
        Need(encoded.Length is > 0 and <= Limit && encoded.All(char.IsAscii));
        var data = Convert.FromBase64String(encoded);
        Need(Convert.ToBase64String(data) == encoded.Trim());
        var plain = Transform(password, data, false);
        try
        {
            var doc = Files.Json(plain);
            Need(doc["version"]!.GetValue<int>() == 1);
            var groups = doc.Rows("groups").Select(g => new PrivateGroup(g.Str("id"), g.Str("name"), g["enabled"]!.GetValue<bool>(),
                g.Strings("ips"), g.Strings("domains"), g.Strings("processes"), g.Str("note"))).ToArray();
            Validate(groups);
            return groups;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    public static PrivateGroup[] Merge(PrivateGroup[] local, PrivateGroup[] remote, bool switches)
    {
        Validate(remote);
        var result = local.ToDictionary(g => g.Id);
        foreach (var g in remote) result[g.Id] = switches ? g : g with { Enabled = result.GetValueOrDefault(g.Id)?.Enabled ?? false };
        var merged = result.Values.ToArray();
        Validate(merged);
        return merged;
    }
}

public sealed class PasswordVault(string root, string binding, bool upload)
{
    readonly byte[] context = Encoding.UTF8.GetBytes("NetworkManager/5/" + (upload ? "upload/" : "import/") + binding);
    string PathName => Files.Child(root, Files.Hash(context) + ".dpapi");
    public void Remember(string password, string confirmation)
    {
        PrivateSync.Password(password, confirmation);
        var bytes = Encoding.UTF8.GetBytes(password);
        try { Files.Atomic(PathName, ProtectedData.Protect(bytes, context, DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    public string Recall()
    {
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(PathName), context, DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    public void Forget() => File.Delete(PathName);
}

// Produce encrypted or plaintext content from the approved local revision, never arbitrary text.
public sealed class PrivateUpload
{
    readonly string revision, encoded;
    readonly Func<PrivateGroup[]> current;
    internal string FileName { get; }
    public PrivateUpload(PrivateGroup[] preview, Func<PrivateGroup[]> current)
    {
        this.current = current;
        FileName = GistLink.Direct;
        revision = Digest(preview);
        Need(revision == Digest(current()));
        encoded = PrivateSync.DumpPlain(preview);
        Need(revision == Digest(preview));
    }
    public PrivateUpload(PrivateGroup[] preview, Func<PrivateGroup[]> current, string password, string confirmation)
    {
        this.current = current;
        FileName = GistLink.Private;
        revision = Digest(preview);
        Need(revision == Digest(current()));
        encoded = PrivateSync.Seal(preview, password, confirmation);
        Need(revision == Digest(preview));
    }
    internal string Checked()
    {
        Need(revision == Digest(current()), "本机直连分组已变化");
        return encoded;
    }
}

public sealed class TokenVault(string root)
{
    static readonly byte[] Context = Encoding.UTF8.GetBytes("NetworkManager/5/github-token");
    string PathName => Files.Child(root, "github-token.dpapi");
    public bool Exists => Files.Exists(PathName);
    public void Remember(string token)
    {
        string trimmed = token.Trim();
        Need(trimmed.Length is >= 20 and <= 400 && trimmed.All(c => !char.IsControl(c) && !char.IsWhiteSpace(c)), "Token 格式无效");
        var bytes = Encoding.UTF8.GetBytes(trimmed);
        try { Files.Atomic(PathName, ProtectedData.Protect(bytes, Context, DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    public string? RecallOrNull()
    {
        try
        {
            if (!Files.Exists(PathName)) return null;
            var bytes = ProtectedData.Unprotect(File.ReadAllBytes(PathName), Context, DataProtectionScope.CurrentUser);
            try
            {
                string value = Encoding.UTF8.GetString(bytes).Trim();
                Need(value.Length is >= 20 and <= 400 && value.All(c => !char.IsControl(c) && !char.IsWhiteSpace(c)));
                return value;
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // An unreadable stored credential must not silently select a different CLI account.
            throw new InvalidDataException("本机 GitHub Token 无法读取或解密，请重新保存或清除后重试。", e);
        }
    }
    public void Forget()
    {
        if (Files.Exists(PathName)) File.Delete(PathName);
    }
}
