using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Graph.Core;

namespace Graph.Editing;

public sealed record VerifiedSignedPackage(string KeyId, string ManifestSha256, PackageManifest Manifest,
    IReadOnlyDictionary<string, string> FileHashes);
public sealed record SignedRegistryEntry(string Id, string Version, string Url, string Sha256);
public sealed record VerifiedRegistryIndex(string KeyId, IReadOnlyList<SignedRegistryEntry> Packages);

/// <summary>Explicit caller-provided trust keys. Signed packages are authenticated, not sandboxed:
/// a trusted in-process C# plug-in still has the application's OS rights. No key fetched from a package
/// or from an untrusted registry is implicitly accepted.</summary>
public sealed class PackageTrustPolicy
{
    public const string SignatureFileName = "nvp-package.signature.json";
    public const string Algorithm = "RSASSA-PSS-SHA256";
    public const int MaxFiles = 256;
    public const long MaxTotalBytes = 128L * 1024 * 1024;
    private const int MaxMetadataBytes = 128 * 1024;
    private const int MaxDepth = 8;
    private readonly IReadOnlyDictionary<string, string> _keys;

    public PackageTrustPolicy(IReadOnlyDictionary<string, string> publicKeys)
    {
        if (publicKeys == null || publicKeys.Count is < 1 or > 64)
            throw new GraphException("Требуется явный реестр от 1 до 64 публичных ключей.", "invalid_trust_policy");
        var copy = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in publicKeys)
        {
            if (!ValidKeyId(pair.Key) || pair.Value == null || pair.Value.Length > 8192 ||
                pair.Value.Contains("PRIVATE KEY", StringComparison.Ordinal))
                throw new GraphException("Допустим только публичный RSA-ключ с корректным идентификатором.", "invalid_trust_policy");
            using var rsa = ImportKey(pair.Value);
            if (!copy.TryAdd(pair.Key, pair.Value)) throw new GraphException("Повторный идентификатор ключа.", "invalid_trust_policy");
        }
        _keys = new ReadOnlyDictionary<string, string>(copy);
    }

    private static bool ValidKeyId(string? key) => key is { Length: >= 1 and <= 64 } &&
        key.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-' or '.');
    private static RSA ImportKey(string pem)
    {
        var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(pem);
            if (rsa.KeySize is < 2048 or > 4096)
                throw new GraphException("RSA-ключ должен иметь длину 2048–4096 бит.", "invalid_trust_policy");
            return rsa;
        }
        catch (GraphException) { rsa.Dispose(); throw; }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            rsa.Dispose();
            throw new GraphException("Некорректный публичный RSA-ключ.", "invalid_trust_policy");
        }
    }

    /// <summary>Portable signing payload: UTF-8, LF, exact key/algorithm, manifest included among sorted file hashes.
    /// Sign these bytes with RSA-PSS SHA-256. Hex digits normalize to lower case. There is no JSON canonicalization ambiguity.</summary>
    public static byte[] SigningPayload(string keyId, IReadOnlyDictionary<string, string> fileHashes)
    {
        if (!ValidKeyId(keyId)) throw BadSignature("Некорректный идентификатор подписанта.");
        var sorted = ValidateFileMap(fileHashes);
        var text = new StringBuilder("NVP-PACKAGE-SIGNATURE-V1\n").Append(Algorithm).Append('\n').Append(keyId).Append('\n');
        foreach (var entry in sorted)
            text.Append(entry.Key).Append('\t').Append(entry.Value).Append('\n');
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    /// <summary>Detached index signature payload. The transport must use HTTPS; the verifier does not
    /// make network requests or install packages. Domain separation prevents using a package signature as a registry signature.</summary>
    public static byte[] RegistrySigningPayload(string keyId, byte[] json)
    {
        if (!ValidKeyId(keyId) || json == null || json.Length is < 1 or > MaxMetadataBytes)
            throw BadSignature("Некорректный индекс реестра.");
        byte[] prefix = Encoding.UTF8.GetBytes("NVP-REGISTRY-INDEX-V1\n" + Algorithm + "\n" + keyId + "\n");
        return prefix.Concat(json).ToArray();
    }

    public VerifiedRegistryIndex VerifyRegistryIndex(string keyId, byte[] json, string encodedSignature)
    {
        byte[] payload = RegistrySigningPayload(keyId, json);
        if (!_keys.TryGetValue(keyId, out var pem))
            throw new GraphException("Подписант индекса не входит в доверенный реестр.", "untrusted_signer");
        if (encodedSignature == null || encodedSignature.Length > 1024) throw BadSignature("Некорректная подпись индекса.");
        byte[] signature;
        try { signature = Convert.FromBase64String(encodedSignature); }
        catch (FormatException) { throw BadSignature("Некорректная подпись индекса Base64."); }
        using (var rsa = ImportKey(pem))
            if (signature.Length != rsa.KeySize / 8 || !rsa.VerifyData(payload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
                throw BadSignature("Подпись индекса не прошла проверку.");
        // Decode exactly the bytes used in the verified payload, not the mutable caller array.
        string text;
        try { text = new UTF8Encoding(false, true).GetString(payload, payload.Length - json.Length, json.Length); }
        catch (DecoderFallbackException) { throw BadSignature("Индекс должен быть UTF-8."); }
        using var doc = ParseSignature(text);
        var root = doc.RootElement;
        ExactFields(root, "schemaVersion", "packages");
        if (root.GetProperty("schemaVersion").ValueKind != JsonValueKind.Number ||
            !root.GetProperty("schemaVersion").TryGetInt32(out int schema) || schema != 1 ||
            root.GetProperty("packages").ValueKind != JsonValueKind.Array || root.GetProperty("packages").GetArrayLength() > MaxFiles)
            throw BadSignature("Некорректный индекс реестра.");
        var entries = new List<SignedRegistryEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in root.GetProperty("packages").EnumerateArray())
        {
            ExactFields(entry, "id", "version", "url", "sha256");
            string Read(string name) => entry.GetProperty(name).ValueKind == JsonValueKind.String
                ? entry.GetProperty(name).GetString()! : throw BadSignature("Неверный тип поля индекса.");
            string id = Read("id"), version = Read("version"), url = Read("url"), sha = Read("sha256");
            if (!SafeSegment(id) || id.Length is < 2 or > 64 || !SafeSegment(version) || !SemVer.TryParse(version, out _) ||
                !seen.Add(id + "/" + version) || sha.Length != 64 || !sha.All(Uri.IsHexDigit) ||
                url.Length > 2048 || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
                throw BadSignature("Недопустимая запись индекса: требуется HTTPS, SemVer и SHA-256.");
            entries.Add(new SignedRegistryEntry(id, version, uri.AbsoluteUri, sha.ToLowerInvariant()));
        }
        return new VerifiedRegistryIndex(keyId, entries.AsReadOnly());
    }

    /// <summary>Check bytes from a previously verified registry entry. The stream remains open.
    /// This is only integrity verification; callers must authenticate the index and authorize local install.</summary>
    public static void VerifyArchive(Stream archive, SignedRegistryEntry entry)
    {
        if (archive == null || entry == null || entry.Sha256 is not { Length: 64 } || !entry.Sha256.All(Uri.IsHexDigit))
            throw new GraphException("Некорректный архив или метаданные.", "invalid_package_signature");
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long bytes = 0;
        int n;
        while ((n = archive.Read(buffer, 0, buffer.Length)) != 0)
        {
            if ((bytes += n) > MaxTotalBytes) throw new GraphException("Превышен лимит архива.", "package_limit");
            sha.AppendData(buffer, 0, n);
        }
        if (!CryptographicOperations.FixedTimeEquals(sha.GetHashAndReset(), Convert.FromHexString(entry.Sha256)))
            throw new GraphException("SHA-256 архива не соответствует индексу.", "integrity_error");
    }

    public VerifiedSignedPackage VerifyDirectory(string directory)
    {
        string root = Path.GetFullPath(directory);
        EnsureSafeDirectory(root);
        string signaturePath = Path.Combine(root, SignatureFileName);
        string signatureJson = ReadMetadata(signaturePath);
        using var doc = ParseSignature(signatureJson);
        var signature = doc.RootElement;
        ExactFields(signature, "schemaVersion", "keyId", "algorithm", "files", "signature");
        if (signature.GetProperty("schemaVersion").ValueKind != JsonValueKind.Number ||
            !signature.GetProperty("schemaVersion").TryGetInt32(out var version) || version != 1 ||
            signature.GetProperty("algorithm").ValueKind != JsonValueKind.String ||
            signature.GetProperty("algorithm").GetString() != Algorithm ||
            signature.GetProperty("keyId").ValueKind != JsonValueKind.String ||
            !ValidKeyId(signature.GetProperty("keyId").GetString()))
            throw BadSignature("Неподдерживаемый формат подписи.");
        string keyId = signature.GetProperty("keyId").GetString()!;
        if (!_keys.TryGetValue(keyId, out var pem))
            throw new GraphException($"Подписант {keyId} не входит в доверенный реестр.", "untrusted_signer");
        if (signature.GetProperty("files").ValueKind != JsonValueKind.Object)
            throw BadSignature("Ожидается карта файлов и SHA-256.");
        var supplied = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in signature.GetProperty("files").EnumerateObject())
        {
            if (supplied.Count >= MaxFiles || file.Value.ValueKind != JsonValueKind.String ||
                !supplied.TryAdd(file.Name, file.Value.GetString()!))
                throw BadSignature("Некорректная карта файлов подписи.");
        }
        var hashes = ValidateFileMap(supplied);
        byte[] signatureBytes;
        if (signature.GetProperty("signature").ValueKind != JsonValueKind.String || signature.GetProperty("signature").GetString() is not string encoded || encoded.Length > 1024)
            throw BadSignature("Некорректная подпись.");
        try { signatureBytes = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw BadSignature("Некорректная подпись Base64."); }
        using (var rsa = ImportKey(pem))
        {
            if (signatureBytes.Length != rsa.KeySize / 8 ||
                !rsa.VerifyData(SigningPayload(keyId, hashes), signatureBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
                throw BadSignature("Подпись пакета не прошла криптографическую проверку.");
        }

        // Exact payload set: no unlisted managed/native dependencies, symlinks, or extra executable files.
        var actual = EnumeratePayload(root);
        if (!actual.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(hashes.Keys))
            throw new GraphException("Набор файлов не совпадает с подписанным списком.", "integrity_error");
        foreach (var file in hashes)
            if (!string.Equals(PackageManifest.ComputeFileSha256(actual[file.Key]), file.Value, StringComparison.OrdinalIgnoreCase))
                throw new GraphException($"Изменён подписанный файл {file.Key}.", "integrity_error");
        string manifestJson = ReadMetadata(actual[PackageManifest.FileName], out string manifestReadHash);
        // Metadata read is bounded and checked against the same signed digest to detect changes during validation.
        if (!string.Equals(manifestReadHash, hashes[PackageManifest.FileName], StringComparison.OrdinalIgnoreCase))
            throw new GraphException("Манифест был изменён во время проверки.", "integrity_error");
        using (var manifestDocument = ParseSignature(manifestJson))
        {
            if (manifestDocument.RootElement.ValueKind != JsonValueKind.Object ||
                manifestDocument.RootElement.EnumerateObject().GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
                throw BadSignature("Повторные поля манифеста недопустимы.");
            foreach (var prop in manifestDocument.RootElement.EnumerateObject())
                if (prop.Name.Equals("dependencies", StringComparison.OrdinalIgnoreCase) && prop.Value.ValueKind == JsonValueKind.Object &&
                    prop.Value.EnumerateObject().GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
                    throw BadSignature("Повторные зависимости манифеста недопустимы.");
        }
        var manifest = PackageManifest.Parse(manifestJson);
        if (!SafeSegment(manifest.Id) || !SafeSegment(manifest.Version) ||
            !SafeRelativePath(manifest.EntryAssembly) || !hashes.TryGetValue(manifest.EntryAssembly, out var digest) ||
            !string.Equals(digest, manifest.Sha256, StringComparison.OrdinalIgnoreCase))
            throw BadSignature("Манифест не соответствует подписанным путям и хешам.");
        return new VerifiedSignedPackage(keyId, hashes[PackageManifest.FileName], manifest,
            new ReadOnlyDictionary<string, string>(hashes));
    }

    // Copied packages must be reverified before install, and again before loading.
    internal static void EnsureSafeDirectory(string path)
    {
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new GraphException("Ссылки и junction запрещены в доверенном каталоге.", "unsafe_package_path");
    }

    private static SortedDictionary<string, string> ValidateFileMap(IReadOnlyDictionary<string, string> map)
    {
        if (map == null || map.Count is < 2 or > MaxFiles || !map.ContainsKey(PackageManifest.FileName))
            throw BadSignature("Требуется манифест и подписанные файлы (не более 256).");
        var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var insensitive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in map)
        {
            if (!SafeRelativePath(pair.Key) || string.Equals(pair.Key, SignatureFileName, StringComparison.OrdinalIgnoreCase) ||
                pair.Value is not { Length: 64 } || !pair.Value.All(Uri.IsHexDigit) ||
                !insensitive.Add(pair.Key))
                throw BadSignature("Недопустимый путь, хеш или дублирующийся файл подписи.");
            sorted.Add(pair.Key, pair.Value.ToLowerInvariant());
        }
        // Reject directory aliases as well as file aliases on case-insensitive file systems.
        var segments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string relative in sorted.Keys)
        {
            string accumulated = "";
            foreach (string segment in relative.Split('/'))
            {
                accumulated = accumulated.Length == 0 ? segment : accumulated + "/" + segment;
                if (segments.TryGetValue(accumulated, out var prior) && prior != accumulated)
                    throw BadSignature("Недопустимы каталоги, отличающиеся только регистром.");
                segments[accumulated] = accumulated;
            }
        }
        return sorted;
    }

    private static bool SafeRelativePath(string? path) =>
        path is { Length: >= 1 and <= 240 } && path.Split('/') is var parts &&
        parts.Length <= MaxDepth && parts.All(SafeSegment);

    private static bool SafeSegment(string? text)
    {
        if (text is not { Length: >= 1 and <= 120 } || text is "." or ".." || text.EndsWith(".", StringComparison.Ordinal) ||
            !text.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or '-' or '.'))
            return false;
        string stem = text.Split('.')[0];
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase))
            return false;
        return !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
            stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && stem[3] is >= '1' and <= '9');
    }

    private static SortedDictionary<string, string> EnumeratePayload(string root)
    {
        var result = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var stack = new Stack<(DirectoryInfo Dir, int Depth)>();
        stack.Push((new DirectoryInfo(root), 0));
        long bytes = 0;
        int visited = 0;
        while (stack.Count > 0)
        {
            var (dir, depth) = stack.Pop();
            foreach (var item in dir.EnumerateFileSystemInfos())
            {
                if (++visited > MaxFiles * 2 || (item.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new GraphException("Превышен лимит каталога или встречена символическая ссылка.", "unsafe_package_path");
                if (item is DirectoryInfo child)
                {
                    if (depth >= MaxDepth - 1 || !SafeSegment(child.Name))
                        throw new GraphException("Недопустимый каталог пакета.", "unsafe_package_path");
                    stack.Push((child, depth + 1));
                    continue;
                }
                string relative = Path.GetRelativePath(root, item.FullName).Replace(Path.DirectorySeparatorChar, '/');
                if (relative == SignatureFileName) continue;
                if (item is not FileInfo file || !SafeRelativePath(relative) || result.Count >= MaxFiles ||
                    file.Length > MaxTotalBytes || (bytes += file.Length) > MaxTotalBytes)
                    throw new GraphException("Недопустимый файл или размер пакета.", "package_limit");
                result.Add(relative, item.FullName);
            }
        }
        return result;
    }

    private static string ReadMetadata(string path) => ReadMetadata(path, out _);

    private static string ReadMetadata(string path, out string sha256)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw BadSignature("Не найден подписанный метадокумент.");
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length is < 1 or > MaxMetadataBytes)
            throw BadSignature("Недопустимый метадокумент.");
        using var stream = File.OpenRead(path);
        if (stream.Length is < 1 or > MaxMetadataBytes) throw BadSignature("Превышен лимит метадокумента.");
        byte[] bytes = new byte[(int)stream.Length];
        int read = 0;
        while (read < bytes.Length)
        {
            int n = stream.Read(bytes, read, bytes.Length - read);
            if (n == 0) throw BadSignature("Метадокумент изменился при чтении.");
            read += n;
        }
        if (stream.ReadByte() != -1) throw BadSignature("Метадокумент изменился при чтении.");
        sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        try { return new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException) { throw BadSignature("Метадокумент должен быть UTF-8."); }
    }

    private static JsonDocument ParseSignature(string json)
    {
        try { return JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 }); }
        catch (JsonException) { throw BadSignature("Некорректный JSON подписи."); }
    }

    private static void ExactFields(JsonElement value, params string[] fields)
    {
        if (value.ValueKind != JsonValueKind.Object) throw BadSignature("Требуется объект подписи.");
        var names = value.EnumerateObject().Select(p => p.Name).ToArray();
        if (names.Length != fields.Length || !names.ToHashSet(StringComparer.Ordinal).SetEquals(fields))
            throw BadSignature("Неизвестные, повторные или отсутствующие поля подписи.");
    }

    private static GraphException BadSignature(string message) => new(message, "invalid_package_signature");
}
