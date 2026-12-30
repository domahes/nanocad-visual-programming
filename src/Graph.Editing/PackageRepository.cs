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
    IReadOnlyDictionary<string, string>? Dependencies = null,
    string? SigningKeyId = null,
    string? SignedManifestSha256 = null);

/// <summary>
/// Local package repository manager implementing SemVer checks, SHA-256 integrity verification,
/// dependency validation, explicit trust policy, and isolated loading via NodeModuleLoader.
/// </summary>
public sealed class PackageRepository
{
    private const string RegistryFileName = "installed-packages.json";
    private readonly string _installRoot;
    private readonly SemVer _coreVersion;
    private readonly PackageTrustPolicy? _trustPolicy;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public string InstallRoot => _installRoot;

    public PackageRepository(string installRoot, string coreVersion = "2.0.0", PackageTrustPolicy? trustPolicy = null)
    {
        if (string.IsNullOrWhiteSpace(installRoot))
            throw new GraphException("Укажите каталог хранения пакетов.", "invalid_arguments");
        _installRoot = Path.GetFullPath(installRoot);
        _trustPolicy = trustPolicy;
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
        foreach (string manifestPath in _trustPolicy == null
            ? Directory.EnumerateFiles(fullRepo, PackageManifest.FileName, SearchOption.AllDirectories)
            : FindSignedManifests(fullRepo))
        {
            string pkgDir = Path.GetDirectoryName(manifestPath)!;
            var (manifest, _) = ReadAndValidate(pkgDir);
            found.Add((pkgDir, manifest));
        }
        return found.OrderBy(x => x.Item2.Id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public InstalledPackageRecord Install(string packageDir, bool trustedSource)
    {
        if (!trustedSource)
            throw new GraphException("Установка пакета требует явного подтверждения доверенного источника.", "untrusted_source");

        var (manifest, signed) = ReadAndValidate(packageDir);
        var installed = ListInstalled().ToList();
        var existing = installed.FirstOrDefault(p => string.Equals(p.Id, manifest.Id, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
            throw new GraphException($"Пакет «{manifest.Id}» уже установлен ({existing.Version}). Используйте update.", "package_exists");

        ValidateDependencies(manifest, installed);
        var rec = CopyPackage(packageDir, manifest, enabled: true, signed: signed);
        installed.Add(rec);
        SaveRegistry(installed);
        return rec;
    }

    public InstalledPackageRecord Update(string packageDir, bool trustedSource)
    {
        if (!trustedSource)
            throw new GraphException("Обновление пакета требует явного подтверждения доверенного источника.", "untrusted_source");

        var (manifest, signed) = ReadAndValidate(packageDir);
        var installed = ListInstalled().ToList();
        var existing = installed.FirstOrDefault(p => string.Equals(p.Id, manifest.Id, StringComparison.OrdinalIgnoreCase))
            ?? throw new GraphException($"Пакет «{manifest.Id}» не установлен.", "package_not_found");
        if (existing.SigningKeyId != null && (signed == null || existing.SigningKeyId != signed.KeyId))
            throw new GraphException("Нельзя обновить подписанный пакет без прежнего ключа. Ротация ключа требует отдельной авторизации.", "untrusted_signer");

        if (!SemVer.TryParse(existing.Version, out var oldVer) ||
            !SemVer.TryParse(manifest.Version, out var newVer) ||
            newVer.CompareTo(oldVer) <= 0)
            throw new GraphException($"Версия обновления «{manifest.Version}» должна быть новее установленной «{existing.Version}».", "invalid_version");

        ValidateDependencies(manifest, installed);
        var rec = CopyPackage(packageDir, manifest, enabled: existing.Enabled, signed: signed);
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
        if (enabled && (_trustPolicy != null || installed[idx].SigningKeyId != null))
            VerifyInstalled(installed[idx]);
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

        EnsureInstalledPath(target);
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
        return VerifyInstalled(rec);
    }

    private bool VerifyInstalled(InstalledPackageRecord rec)
    {
        string id = rec.Id;
        EnsureInstalledPath(rec);
        if (_trustPolicy != null || rec.SigningKeyId != null || rec.SignedManifestSha256 != null)
        {
            if (_trustPolicy == null || rec.SigningKeyId == null || rec.SignedManifestSha256 == null)
                throw new GraphException("Пакет требует исходную политику доверенных ключей и подпись.", "untrusted_signer");
            var signed = _trustPolicy.VerifyDirectory(rec.InstalledDir);
            if (!string.Equals(signed.KeyId, rec.SigningKeyId, StringComparison.Ordinal) ||
                !string.Equals(signed.ManifestSha256, rec.SignedManifestSha256, StringComparison.OrdinalIgnoreCase) ||
                signed.Manifest.Id != rec.Id || signed.Manifest.Version != rec.Version ||
                signed.Manifest.EntryAssembly != rec.EntryAssembly ||
                !string.Equals(signed.Manifest.Sha256, rec.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new GraphException("Подписанный пакет не совпадает с записью установки.", "integrity_error");
            return true;
        }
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
        var enabled = ListInstalled().Where(rec => rec.Enabled).ToArray();
        // Validate every enabled package before executing the first module initializer.
        foreach (var rec in enabled) VerifyInstalled(rec);
        foreach (var rec in enabled)
        {
            string dllPath = Path.Combine(rec.InstalledDir, rec.EntryAssembly);
            loaded.Add(NodeModuleLoader.LoadAssembly(dllPath, new[] { _installRoot }));
        }
        return loaded.AsReadOnly();
    }

    private (PackageManifest Manifest, VerifiedSignedPackage? Signed) ReadAndValidate(string packageDir)
    {
        if (_trustPolicy != null)
        {
            var signed = _trustPolicy.VerifyDirectory(packageDir);
            return (signed.Manifest, signed);
        }
        // Unsigned legacy packages remain an explicitly trusted local workflow only.
        if (File.Exists(Path.Combine(Path.GetFullPath(packageDir), PackageTrustPolicy.SignatureFileName)))
            throw new GraphException("Для подписанного пакета укажите доверенные публичные ключи.", "untrusted_signer");
        string manifestPath = Path.Combine(Path.GetFullPath(packageDir), PackageManifest.FileName);
        if (!File.Exists(manifestPath))
            throw new GraphException($"Не найден {PackageManifest.FileName} в «{packageDir}».", "file_not_found");
        var manifest = PackageManifest.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
        _ = manifest.Validate(packageDir);
        return (manifest, null);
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

    private InstalledPackageRecord CopyPackage(string sourceDir, PackageManifest manifest, bool enabled, VerifiedSignedPackage? signed)
    {
        string fullSource = Path.GetFullPath(sourceDir);
        string destDir = Path.Combine(_installRoot, manifest.Id, manifest.Version);
        if (signed != null)
            CopySignedPackage(fullSource, destDir, signed);
        else
        {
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
            manifest.Dependencies, signed?.KeyId, signed?.ManifestSha256);
    }

    private void SaveRegistry(IReadOnlyList<InstalledPackageRecord> items)
    {
        Directory.CreateDirectory(_installRoot);
        string temp = Path.Combine(_installRoot, $".registry-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(items, JsonOptions), new UTF8Encoding(false));
            File.Move(temp, RegistryPath(), overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private void CopySignedPackage(string sourceRoot, string destDir, VerifiedSignedPackage signed)
    {
        var policy = _trustPolicy ?? throw new GraphException("Требуется политика ключей.", "invalid_trust_policy");
        if (string.Equals(sourceRoot, destDir, StringComparison.OrdinalIgnoreCase) ||
            destDir.StartsWith(sourceRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new GraphException("Каталог установки не может находиться внутри исходного пакета.", "unsafe_package_path");
        PackageTrustPolicy.EnsureSafeDirectory(_installRoot);
        Directory.CreateDirectory(_installRoot);
        string parent = Path.GetDirectoryName(destDir)!;
        PackageTrustPolicy.EnsureSafeDirectory(parent);
        Directory.CreateDirectory(parent);
        if (Directory.Exists(destDir) || File.Exists(destDir))
            throw new GraphException("Каталог версии уже существует, не перезаписываю подписанную версию.", "package_exists");
        string stage = Path.Combine(_installRoot, $".package-{Guid.NewGuid():N}.tmp");
        Directory.CreateDirectory(stage);
        try
        {
            long remaining = PackageTrustPolicy.MaxTotalBytes + 128 * 1024;
            byte[] buffer = new byte[81920];
            foreach (string relative in signed.FileHashes.Keys.Append(PackageTrustPolicy.SignatureFileName))
            {
                string local = relative.Replace('/', Path.DirectorySeparatorChar);
                string input = Path.Combine(sourceRoot, local);
                var info = new FileInfo(input);
                PackageTrustPolicy.EnsureSafeDirectory(info.DirectoryName!);
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > PackageTrustPolicy.MaxTotalBytes)
                    throw new GraphException("Исходный пакет изменился после проверки.", "integrity_error");
                string output = Path.Combine(stage, local);
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                using var source = File.OpenRead(input);
                using var target = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                int n;
                while ((n = source.Read(buffer, 0, buffer.Length)) != 0)
                {
                    remaining -= n;
                    if (remaining < 0) throw new GraphException("Превышен лимит копии подписанного пакета.", "package_limit");
                    target.Write(buffer, 0, n);
                }
            }
            var copied = policy.VerifyDirectory(stage);
            if (copied.KeyId != signed.KeyId || copied.ManifestSha256 != signed.ManifestSha256 ||
                !copied.FileHashes.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(signed.FileHashes.Keys) ||
                copied.FileHashes.Any(kv => signed.FileHashes[kv.Key] != kv.Value))
                throw new GraphException("Копия пакета не соответствует проверенному источнику.", "integrity_error");
            Directory.Move(stage, destDir);
        }
        finally { if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true); }
    }

    private void EnsureInstalledPath(InstalledPackageRecord record)
    {
        if (string.IsNullOrWhiteSpace(record.Id) || string.IsNullOrWhiteSpace(record.Version) ||
            record.Id is "." or ".." || record.Version is "." or ".." ||
            record.Id.IndexOfAny(new[] { '/', '\\', ':' }) >= 0 || record.Version.IndexOfAny(new[] { '/', '\\', ':' }) >= 0)
            throw new GraphException("Некорректный путь установленного пакета.", "unsafe_package_path");
        string expected = Path.GetFullPath(Path.Combine(_installRoot, record.Id, record.Version));
        string rootPrefix = _installRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!expected.StartsWith(rootPrefix, comparison) ||
            !string.Equals(expected, Path.GetFullPath(record.InstalledDir), comparison))
            throw new GraphException("Некорректный путь установленного пакета.", "unsafe_package_path");
        PackageTrustPolicy.EnsureSafeDirectory(expected);
    }

    private static IEnumerable<string> FindSignedManifests(string root)
    {
        PackageTrustPolicy.EnsureSafeDirectory(root);
        var pending = new Stack<(DirectoryInfo Dir, int Depth)>();
        pending.Push((new DirectoryInfo(root), 0));
        int visited = 0;
        while (pending.Count > 0)
        {
            var (dir, depth) = pending.Pop();
            if (++visited > 4096 || depth > 8)
                throw new GraphException("Превышен лимит сканирования репозитория.", "package_limit");
            string path = Path.Combine(dir.FullName, PackageManifest.FileName);
            if (File.Exists(path)) { yield return path; continue; }
            foreach (var child in Directory.EnumerateDirectories(dir.FullName).OrderBy(s => s, StringComparer.Ordinal))
            {
                var info = new DirectoryInfo(child);
                if ((info.Attributes & FileAttributes.ReparsePoint) == 0)
                {
                    if (pending.Count + visited >= 4096)
                        throw new GraphException("Превышен лимит сканирования репозитория.", "package_limit");
                    pending.Push((info, depth + 1));
                }
            }
        }
    }

    private string RegistryPath() => Path.Combine(_installRoot, RegistryFileName);
}
