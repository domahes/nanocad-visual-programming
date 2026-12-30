using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Graph.Core;

namespace Graph.Editing;

public sealed record InstalledPackageRecord(
    string Id,
    string Name,
    string Version,
    int ContractVersion,
    string EntryAssembly,
    string Sha256,
    string InstalledDir,
    bool Enabled,
    DateTimeOffset InstalledAtUtc,
    IReadOnlyDictionary<string, string>? Dependencies = null);

/// <summary>
/// Local package repository manager implementing SemVer checks, SHA-256 integrity verification,
/// dependency validation, explicit trust policy, and isolated loading via NodeModuleLoader.
/// </summary>
public sealed class PackageRepository
{
    private const string RegistryFileName = "installed-packages.json";
    private readonly string _installRoot;
    private readonly SemVer _coreVersion;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public string InstallRoot => _installRoot;

    public PackageRepository(string installRoot, string coreVersion = "2.0.0")
    {
        if (string.IsNullOrWhiteSpace(installRoot))
            throw new GraphException("Укажите каталог хранения пакетов.", "invalid_arguments");
        _installRoot = Path.GetFullPath(installRoot);
        if (!SemVer.TryParse(coreVersion, out _coreVersion))
            _coreVersion = new SemVer(2, 0, 0);
    }

    public IReadOnlyList<InstalledPackageRecord> ListInstalled()
    {
        string path = RegistryPath();
        if (!File.Exists(path)) return Array.Empty<InstalledPackageRecord>();
        var items = JsonSerializer.Deserialize<List<InstalledPackageRecord>>(File.ReadAllText(path, Encoding.UTF8), JsonOptions);
        return items?.OrderBy(p => p.Id, StringComparer.OrdinalIgnoreCase).ToArray() ?? Array.Empty<InstalledPackageRecord>();
    }

    public IReadOnlyList<(string Directory, PackageManifest Manifest)> Discover(string repoDir)
    {
        string fullRepo = Path.GetFullPath(repoDir);
        if (!Directory.Exists(fullRepo))
            throw new GraphException($"Каталог репозитория пакетов не найден: «{repoDir}».", "file_not_found");
        var found = new List<(string, PackageManifest)>();
        foreach (string manifestPath in Directory.EnumerateFiles(fullRepo, PackageManifest.FileName, SearchOption.AllDirectories))
        {
            string pkgDir = Path.GetDirectoryName(manifestPath)!;
            var manifest = PackageManifest.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
            _ = manifest.Validate(pkgDir);
            found.Add((pkgDir, manifest));
        }
        return found.OrderBy(x => x.Item2.Id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public InstalledPackageRecord Install(string packageDir, bool trustedSource)
    {
        if (!trustedSource)
            throw new GraphException("Установка пакета требует явного подтверждения доверенного источника.", "untrusted_source");

        var manifest = ReadAndValidate(packageDir);
        var installed = ListInstalled().ToList();
        var existing = installed.FirstOrDefault(p => string.Equals(p.Id, manifest.Id, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
            throw new GraphException($"Пакет «{manifest.Id}» уже установлен ({existing.Version}). Используйте update.", "package_exists");

        ValidateDependencies(manifest, installed);
        var rec = CopyPackage(packageDir, manifest, enabled: true);
        installed.Add(rec);
        SaveRegistry(installed);
        return rec;
    }

    public InstalledPackageRecord Update(string packageDir, bool trustedSource)
    {
        if (!trustedSource)
            throw new GraphException("Обновление пакета требует явного подтверждения доверенного источника.", "untrusted_source");

        var manifest = ReadAndValidate(packageDir);
        var installed = ListInstalled().ToList();
        var existing = installed.FirstOrDefault(p => string.Equals(p.Id, manifest.Id, StringComparison.OrdinalIgnoreCase))
            ?? throw new GraphException($"Пакет «{manifest.Id}» не установлен.", "package_not_found");

        if (!SemVer.TryParse(existing.Version, out var oldVer) ||
            !SemVer.TryParse(manifest.Version, out var newVer) ||
            newVer.CompareTo(oldVer) <= 0)
            throw new GraphException($"Версия обновления «{manifest.Version}» должна быть новее установленной «{existing.Version}».", "invalid_version");

        ValidateDependencies(manifest, installed);
        var rec = CopyPackage(packageDir, manifest, enabled: existing.Enabled);
        installed.Remove(existing);
        installed.Add(rec);
        SaveRegistry(installed);
        return rec;
    }

    public InstalledPackageRecord SetEnabled(string id, bool enabled)
    {
        var installed = ListInstalled().ToList();
        int idx = installed.FindIndex(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
            throw new GraphException($"Пакет «{id}» не найден.", "package_not_found");
        var updated = installed[idx] with { Enabled = enabled };
        installed[idx] = updated;
        SaveRegistry(installed);
        return updated;
    }

    public void Uninstall(string id)
    {
        var installed = ListInstalled().ToList();
        var target = installed.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? throw new GraphException($"Пакет «{id}» не найден.", "package_not_found");

        foreach (var other in installed)
        {
            if (string.Equals(other.Id, id, StringComparison.OrdinalIgnoreCase)) continue;
            if (other.Dependencies != null && other.Dependencies.ContainsKey(id))
                throw new GraphException($"Невозможно удалить «{id}»: от него зависит пакет «{other.Id}».", "dependency_conflict");
        }

        installed.Remove(target);
        SaveRegistry(installed);
        if (Directory.Exists(target.InstalledDir))
        {
            try { Directory.Delete(target.InstalledDir, recursive: true); } catch { }
        }
    }

    public bool VerifyIntegrity(string id)
    {
        var installed = ListInstalled();
        var rec = installed.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))
            ?? throw new GraphException($"Пакет «{id}» не найден.", "package_not_found");
        string manifestPath = Path.Combine(rec.InstalledDir, PackageManifest.FileName);
        if (!File.Exists(manifestPath))
            throw new GraphException($"Манифест установленного пакета «{id}» отсутствует.", "integrity_error");
        var manifest = PackageManifest.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
        if (!string.Equals(manifest.Sha256, rec.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new GraphException($"Хеш манифеста «{id}» не совпадает с реестром.", "integrity_error");
        _ = manifest.Validate(rec.InstalledDir);
        return true;
    }

    public IReadOnlyList<LoadedNodeModule> LoadEnabledModules()
    {
        var loaded = new List<LoadedNodeModule>();
        foreach (var rec in ListInstalled())
        {
            if (!rec.Enabled) continue;
            VerifyIntegrity(rec.Id);
            string dllPath = Path.Combine(rec.InstalledDir, rec.EntryAssembly);
            loaded.Add(NodeModuleLoader.LoadAssembly(dllPath, new[] { _installRoot }));
        }
        return loaded.AsReadOnly();
    }

    private PackageManifest ReadAndValidate(string packageDir)
    {
        string manifestPath = Path.Combine(Path.GetFullPath(packageDir), PackageManifest.FileName);
        if (!File.Exists(manifestPath))
            throw new GraphException($"Не найден {PackageManifest.FileName} в «{packageDir}».", "file_not_found");
        var manifest = PackageManifest.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
        _ = manifest.Validate(packageDir);
        return manifest;
    }

    private void ValidateDependencies(PackageManifest manifest, IReadOnlyList<InstalledPackageRecord> installed)
    {
        if (manifest.Dependencies == null) return;
        foreach (var (depId, constraint) in manifest.Dependencies)
        {
            if (string.Equals(depId, "nvp.core", StringComparison.OrdinalIgnoreCase))
            {
                if (!_coreVersion.Satisfies(constraint))
                    throw new GraphException(
                        $"Пакет «{manifest.Id}» требует nvp.core {constraint}, текущая версия {_coreVersion}.",
                        "dependency_mismatch");
                continue;
            }
            var dep = installed.FirstOrDefault(p => string.Equals(p.Id, depId, StringComparison.OrdinalIgnoreCase))
                ?? throw new GraphException($"Для пакета «{manifest.Id}» отсутствует зависимость «{depId}» ({constraint}).", "missing_dependency");
            if (!SemVer.TryParse(dep.Version, out var depVer) || !depVer.Satisfies(constraint))
                throw new GraphException(
                    $"Пакет «{manifest.Id}» требует «{depId}» {constraint}, установлена версия {dep.Version}.",
                    "dependency_mismatch");
        }
    }

    private InstalledPackageRecord CopyPackage(string sourceDir, PackageManifest manifest, bool enabled)
    {
        string fullSource = Path.GetFullPath(sourceDir);
        string destDir = Path.Combine(_installRoot, manifest.Id, manifest.Version);
        if (Directory.Exists(destDir)) Directory.Delete(destDir, recursive: true);
        Directory.CreateDirectory(destDir);
        foreach (string file in Directory.EnumerateFiles(fullSource, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(fullSource, file);
            string dst = Path.Combine(destDir, rel);
            string? dstParent = Path.GetDirectoryName(dst);
            if (!string.IsNullOrEmpty(dstParent)) Directory.CreateDirectory(dstParent);
            File.Copy(file, dst, overwrite: true);
        }
        return new InstalledPackageRecord(
            manifest.Id,
            manifest.Name,
            manifest.Version,
            manifest.ContractVersion,
            manifest.EntryAssembly,
            manifest.Sha256,
            destDir,
            enabled,
            DateTimeOffset.UtcNow,
            manifest.Dependencies);
    }

    private void SaveRegistry(IReadOnlyList<InstalledPackageRecord> items)
    {
        Directory.CreateDirectory(_installRoot);
        File.WriteAllText(RegistryPath(), JsonSerializer.Serialize(items, JsonOptions), new UTF8Encoding(false));
    }

    private string RegistryPath() => Path.Combine(_installRoot, RegistryFileName);
}
