using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;

namespace Graph.Core;

public sealed record LoadedNodeModule(
    string ModuleId,
    Version Version,
    int ContractVersion,
    string Path,
    IReadOnlyList<string> NodeTypes);

/// <summary>Loads trusted external IGraphNodeModule assemblies into isolated load contexts.</summary>
public static class NodeModuleLoader
{
    public const int SupportedContractVersion = 1;

    private static readonly object LoadLock = new();
    private static readonly Dictionary<string, LoadedNodeModule> LoadedById = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, LoadedNodeModule> LoadedByPath = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<LoadedNodeModule> Loaded
    {
        get
        {
            lock (LoadLock)
                return Array.AsReadOnly(LoadedByPath.Values.ToArray());
        }
    }

    public static LoadedNodeModule LoadAssembly(string path, IEnumerable<string>? allowedRoots = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            throw new GraphException("Укажите путь к сборке узлов (.dll).", "invalid_module");

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new GraphException($"Недопустимый путь модуля «{path}».", "invalid_module");
        }

        if (allowedRoots != null)
        {
            var roots = allowedRoots
                .Where(r => !string.IsNullOrWhiteSpace(r))
                .Select(NormalizeDirectory)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (roots.Length > 0)
            {
                bool allowed = roots.Any(root =>
                    fullPath.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
                if (!allowed)
                    throw new GraphException("Путь к модулю узлов находится вне разрешённых каталогов.", "access_denied");
            }
        }

        if (!File.Exists(fullPath))
            throw new GraphException($"Файл модуля не найден: «{path}».", "file_not_found");

        lock (LoadLock)
        {
            if (LoadedByPath.TryGetValue(fullPath, out var existing))
                return existing;

            Assembly assembly;
            try
            {
                var context = new PluginLoadContext(fullPath);
                assembly = context.LoadFromAssemblyPath(fullPath);
            }
            catch (Exception ex) when (ex is BadImageFormatException or FileLoadException or IOException or FileNotFoundException)
            {
                throw new GraphException($"Не удалось загрузить сборку «{Path.GetFileName(fullPath)}»: {ex.Message}", "invalid_module");
            }

            Type[] exportedTypes;
            try
            {
                exportedTypes = assembly.GetExportedTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                throw new GraphException(
                    $"Ошибка загрузки типов модуля «{Path.GetFileName(fullPath)}»: {ex.LoaderExceptions.FirstOrDefault()?.Message ?? ex.Message}",
                    "invalid_module");
            }

            var moduleTypes = exportedTypes
                .Where(t => t.IsClass && !t.IsAbstract && typeof(IGraphNodeModule).IsAssignableFrom(t))
                .ToArray();
            if (moduleTypes.Length == 0)
                throw new GraphException(
                    $"В сборке «{Path.GetFileName(fullPath)}» не найдены реализации IGraphNodeModule.",
                    "invalid_module");

            var pendingModules = new List<IGraphNodeModule>(moduleTypes.Length);
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var moduleType in moduleTypes)
            {
                var ctor = moduleType.GetConstructor(Type.EmptyTypes);
                if (ctor == null)
                    throw new GraphException(
                        $"Модуль «{moduleType.FullName}» должен иметь открытый конструктор без параметров.",
                        "invalid_module");

                IGraphNodeModule instance;
                try
                {
                    instance = (IGraphNodeModule)Activator.CreateInstance(moduleType)!;
                }
                catch (Exception ex)
                {
                    throw new GraphException(
                        $"Не удалось создать экземпляр модуля «{moduleType.FullName}»: {ex.Message}",
                        "invalid_module");
                }

                if (string.IsNullOrWhiteSpace(instance.ModuleId) || instance.Version == null)
                    throw new GraphException(
                        $"Модуль «{moduleType.FullName}» должен указывать ModuleId и Version.",
                        "invalid_module");

                if (instance.ContractVersion != SupportedContractVersion)
                    throw new GraphException(
                        $"Неподдерживаемая версия контракта модуля «{instance.ModuleId}»: {instance.ContractVersion} (ожидалась {SupportedContractVersion}).",
                        "incompatible_contract");

                if (!seenIds.Add(instance.ModuleId) || LoadedById.ContainsKey(instance.ModuleId))
                    throw new GraphException(
                        $"Модуль с идентификатором «{instance.ModuleId}» уже загружен.",
                        "module_conflict");

                pendingModules.Add(instance);
            }

            var registry = new Registry();
            foreach (var module in pendingModules)
            {
                try
                {
                    module.RegisterNodes(registry);
                }
                catch (GraphException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    throw new GraphException(
                        $"Ошибка регистрации узлов модуля «{module.ModuleId}»: {ex.Message}",
                        "invalid_module");
                }
            }

            if (registry.Entries.Count == 0)
                throw new GraphException(
                    $"Сборка «{Path.GetFileName(fullPath)}» не зарегистрировала ни одного узла.",
                    "invalid_module");

            NodeCatalog.RegisterBatch(registry.Entries);

            var allNodeTypes = Array.AsReadOnly(registry.Entries.Select(e => e.Descriptor.Type).ToArray());
            var primary = pendingModules[0];
            var record = new LoadedNodeModule(primary.ModuleId, primary.Version, primary.ContractVersion, fullPath, allNodeTypes);
            LoadedByPath[fullPath] = record;
            foreach (var module in pendingModules)
                LoadedById[module.ModuleId] = new LoadedNodeModule(
                    module.ModuleId, module.Version, module.ContractVersion, fullPath, allNodeTypes);
            return record;
        }
    }

    public static IReadOnlyList<LoadedNodeModule> LoadDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            throw new GraphException($"Каталог модулей не найден: «{directory}».", "file_not_found");

        string fullDir = NormalizeDirectory(directory);
        var dlls = Directory.EnumerateFiles(fullDir, "*.dll", SearchOption.TopDirectoryOnly)
            .Where(p => !Path.GetFileName(p).StartsWith("Graph.", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();

        var loaded = new List<LoadedNodeModule>(dlls.Length);
        foreach (string dll in dlls)
            loaded.Add(LoadAssembly(dll, new[] { fullDir }));
        return loaded.AsReadOnly();
    }

    private static string NormalizeDirectory(string dir) =>
        Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private sealed class Registry : IGraphNodeRegistry
    {
        public List<(NodeDescriptor Descriptor, Func<NodeExecutionContext, object> Execute)> Entries { get; } = new();

        public void Register(NodeDescriptor descriptor, Func<NodeExecutionContext, object> execute)
        {
            Entries.Add((descriptor, execute));
        }
    }

    private sealed class PluginLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;

        public PluginLoadContext(string pluginPath) : base(name: Path.GetFileNameWithoutExtension(pluginPath), isCollectible: false)
        {
            _resolver = new AssemblyDependencyResolver(pluginPath);
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (string.Equals(assemblyName.Name, "Graph.Core", StringComparison.OrdinalIgnoreCase))
                return null;

            foreach (var loaded in Default.Assemblies)
            {
                if (string.Equals(loaded.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase))
                    return null;
            }

            string? path = _resolver.ResolveAssemblyToPath(assemblyName);
            return path != null ? LoadFromAssemblyPath(path) : null;
        }
    }
}
