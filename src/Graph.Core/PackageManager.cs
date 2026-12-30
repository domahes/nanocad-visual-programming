using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Graph.Core;

public readonly record struct SemVer(int Major, int Minor, int Patch, string PreRelease = "") : IComparable<SemVer>
{
    private static readonly Regex Pattern = new(@"^(?<maj>0|[1-9]\d*)\.(?<min>0|[1-9]\d*)\.(?<pat>0|[1-9]\d*)(?:-(?<pre>[0-9A-Za-z.-]+))?$", RegexOptions.Compiled);

    public static bool TryParse(string? raw, out SemVer version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var m = Pattern.Match(raw.Trim());
        if (!m.Success) return false;
        if (!int.TryParse(m.Groups["maj"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int maj) ||
            !int.TryParse(m.Groups["min"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int min) ||
            !int.TryParse(m.Groups["pat"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int pat))
            return false;
        version = new SemVer(maj, min, pat, m.Groups["pre"].Value);
        return true;
    }

    public bool Satisfies(string constraint)
    {
        if (string.IsNullOrWhiteSpace(constraint) || constraint.Trim() == "*") return true;
        string c = constraint.Trim();
        if (c.StartsWith(">=", StringComparison.Ordinal))
            return TryParse(c.Substring(2), out var target) && CompareTo(target) >= 0;
        if (c.StartsWith("^", StringComparison.Ordinal))
        {
            if (!TryParse(c.Substring(1), out var target)) return false;
            if (CompareTo(target) < 0) return false;
            if (target.Major > 0) return Major == target.Major;
            if (target.Minor > 0) return Major == 0 && Minor == target.Minor;
            return Major == 0 && Minor == 0 && Patch == target.Patch;
        }
        if (c.StartsWith("~", StringComparison.Ordinal))
        {
            if (!TryParse(c.Substring(1), out var target)) return false;
            return CompareTo(target) >= 0 && Major == target.Major && Minor == target.Minor;
        }
        return TryParse(c, out var exact) && CompareTo(exact) == 0;
    }

    public int CompareTo(SemVer other)
    {
        int c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;
        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;
        bool aPre = !string.IsNullOrEmpty(PreRelease);
        bool bPre = !string.IsNullOrEmpty(other.PreRelease);
        if (aPre == bPre) return StringComparer.Ordinal.Compare(PreRelease, other.PreRelease);
        return aPre ? -1 : 1;
    }

    public override string ToString() =>
        string.IsNullOrEmpty(PreRelease) ? $"{Major}.{Minor}.{Patch}" : $"{Major}.{Minor}.{Patch}-{PreRelease}";
}

/// <summary>Validated manifest (nvp-package.json) for trusted NVP node packages.</summary>
public sealed record PackageManifest(
    int SchemaVersion,
    string Id,
    string Name,
    string Version,
    int ContractVersion,
    string EntryAssembly,
    string Sha256,
    string Description = "",
    string Author = "",
    IReadOnlyDictionary<string, string>? Dependencies = null)
{
    public const string FileName = "nvp-package.json";
    public const int CurrentSchemaVersion = 1;
    private static readonly Regex IdPattern = new(@"^[a-zA-Z0-9][a-zA-Z0-9._-]{1,63}$", RegexOptions.Compiled);
    private static readonly Regex Hex64Pattern = new(@"^[0-9a-fA-F]{64}$", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static PackageManifest Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new GraphException("Пустой манифест пакета.", "invalid_manifest");
        PackageManifest? manifest;
        try { manifest = JsonSerializer.Deserialize<PackageManifest>(json, JsonOptions); }
        catch (JsonException ex)
        {
            throw new GraphException($"Некорректный JSON манифеста пакета: {ex.Message}", "invalid_manifest");
        }
        if (manifest == null)
            throw new GraphException("Не удалось разобрать манифест пакета.", "invalid_manifest");
        manifest.ValidateMetadata();
        return manifest;
    }

    public void ValidateMetadata()
    {
        if (SchemaVersion != CurrentSchemaVersion)
            throw new GraphException($"Неподдерживаемая версия схемы манифеста: {SchemaVersion} (ожидается {CurrentSchemaVersion}).", "invalid_manifest");
        if (string.IsNullOrWhiteSpace(Id) || !IdPattern.IsMatch(Id))
            throw new GraphException($"Недопустимый идентификатор пакета «{Id}».", "invalid_manifest");
        if (string.IsNullOrWhiteSpace(Name))
            throw new GraphException($"Отсутствует имя пакета «{Id}».", "invalid_manifest");
        if (!SemVer.TryParse(Version, out _))
            throw new GraphException($"Недопустимая версия SemVer «{Version}» в пакете «{Id}».", "invalid_manifest");
        if (ContractVersion != NodeModuleLoader.SupportedContractVersion)
            throw new GraphException(
                $"Несовместимый ContractVersion={ContractVersion} в пакете «{Id}» (ожидается {NodeModuleLoader.SupportedContractVersion}).",
                "contract_mismatch");
        if (string.IsNullOrWhiteSpace(EntryAssembly) ||
            !EntryAssembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
            Path.IsPathRooted(EntryAssembly) ||
            EntryAssembly.Contains("..", StringComparison.Ordinal))
            throw new GraphException($"Недопустимый относительный путь EntryAssembly «{EntryAssembly}» в пакете «{Id}».", "invalid_manifest");
        if (string.IsNullOrWhiteSpace(Sha256) || !Hex64Pattern.IsMatch(Sha256))
            throw new GraphException($"Ожидается SHA-256 (64 hex-символа) в пакете «{Id}».", "invalid_manifest");
    }

    public string Validate(string packageDir)
    {
        ValidateMetadata();
        string fullRoot = Path.GetFullPath(packageDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string entryPath = Path.GetFullPath(Path.Combine(fullRoot, EntryAssembly));
        if (!entryPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new GraphException($"EntryAssembly выходит за пределы каталога пакета «{Id}».", "access_denied");
        if (!File.Exists(entryPath))
            throw new GraphException($"Файл сборки «{EntryAssembly}» не найден в пакете «{Id}».", "file_not_found");
        string actualHash = ComputeFileSha256(entryPath);
        if (!string.Equals(actualHash, Sha256, StringComparison.OrdinalIgnoreCase))
            throw new GraphException(
                $"Нарушена целостность пакета «{Id}»: ожидался SHA-256 {Sha256}, фактически {actualHash}.",
                "integrity_error");
        return entryPath;
    }

    public static string ComputeFileSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }
}
