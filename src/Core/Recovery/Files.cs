using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NetworkManager.Core.Recovery;

internal static class Files
{
    internal static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    internal static void Require(bool ok, string error = "Invalid recovery data")
    {
        if (!ok) throw new InvalidDataException(error);
    }

    internal static string Leaf(string id)
    {
        Require(id is not null && Regex.IsMatch(id, @"\A[A-Za-z0-9][A-Za-z0-9._-]{0,80}\z"));
        return Relative(id!);
    }

    internal static string Relative(string path)
    {
        Require(!string.IsNullOrWhiteSpace(path) && path.Length < 2048);
        string[] parts = path.Replace('\\','/').Split('/');
        Require(parts.Length <= 48);
        foreach (var part in parts)
        {
            Require(part.Length is > 0 and <= 255 && !part.EndsWith('.') && !part.EndsWith(' ') &&
                part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
                !Regex.IsMatch(part, @"\A(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³])(\.|$)", RegexOptions.IgnoreCase));
        }
        return string.Join('/', parts);
    }

    internal static bool Exists(string path)
    {
        try
        {
            var attr = File.GetAttributes(path);
            Require(!attr.HasFlag(FileAttributes.ReparsePoint), "Linked recovery entry");
            return true;
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal static string Child(string root, string name)
    {
        Require(Exists(root) && Directory.Exists(root), "Invalid parent");
        string path = root;
        foreach (var part in Relative(name).Split('/'))
        {
            path = Path.Combine(path, part);
            Exists(path);
        }
        return path;
    }

    internal static void CheckTree(string dir, int depth = 0)
    {
        Require(depth <= 48 && Exists(dir));
        foreach (string path in Directory.EnumerateFileSystemEntries(dir))
        {
            Require(Exists(path));
            if (Directory.Exists(path)) CheckTree(path, depth + 1);
        }
    }

    internal static void Atomic(string target, byte[] content, bool replace = true)
    {
        Exists(target);
        string temp = Path.Combine(Path.GetDirectoryName(target)!, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(content);
                output.Flush(true);
            }
            AtomicReplacement.Retry(() => File.Move(temp, target, replace));
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
    internal static string Text(byte[] data) => new UTF8Encoding(false,true).GetString(data).TrimStart('\uFEFF');

    internal static JsonObject Json(byte[] data)
    {
        using var doc = JsonDocument.Parse(Text(data));
        Check(doc.RootElement);
        return JsonNode.Parse(doc.RootElement.GetRawText())!.AsObject();
        static void Check(JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Object)
            {
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var pair in value.EnumerateObject()) { Require(keys.Add(pair.Name)); Check(pair.Value); }
            }
            if (value.ValueKind == JsonValueKind.Array)
                foreach (var child in value.EnumerateArray()) Check(child);
        }
    }

    internal static JsonObject Read(string path) => Json(File.ReadAllBytes(path));
    internal static string String(this JsonObject record, string key)
        => record[key]?.GetValue<string>() ?? throw new InvalidDataException("Missing required field: " + key);
    internal static void Save(string path, object data, bool replace = true)
        => Atomic(path, JsonSerializer.SerializeToUtf8Bytes(data), replace);
}
