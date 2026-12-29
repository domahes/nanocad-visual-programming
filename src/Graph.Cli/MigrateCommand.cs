using System;
using System.IO;
using System.Text;
using System.Text.Json;
using Graph.Core;
using Graph.Editing;

namespace Graph.Cli;

internal static class MigrateCommand
{
    public const string Usage = "Graph.Cli migrate <file.json|.nvp> [--check | --out <new-file>]";

    public static int Run(string[] args)
    {
        if (args.Length < 2 || args[1].StartsWith("--", StringComparison.Ordinal))
            return PrintUsage();

        bool check = false;
        string? output = null;
        for (int i = 2; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--check" when !check && output == null:
                    check = true;
                    break;
                case "--out" when !check && output == null && i + 1 < args.Length:
                    output = args[++i];
                    break;
                default:
                    return PrintUsage();
            }
        }

        try
        {
            var result = GraphMigrator.Read(args[1]);
            if (output != null)
            {
                if (!string.Equals(Path.GetExtension(args[1]), Path.GetExtension(output), StringComparison.OrdinalIgnoreCase) ||
                    output.EndsWith(".nvpsub.json", StringComparison.OrdinalIgnoreCase))
                {
                    Console.Error.WriteLine("Расширение нового файла должно совпадать с форматом исходного графа.");
                    return 2;
                }
                WriteNewFile(output, result.Json);
                Console.WriteLine($"Сохранено в «{output}».");
            }
            Console.WriteLine(result.Changed ? "Исходный файл требует нормализации." : "Формат уже актуален.");
            foreach (var diagnostic in result.Diagnostics)
                Console.Error.WriteLine($"[{diagnostic.Code}] {diagnostic.Message}");
            return check && result.Changed ? 3 : 0;
        }
        catch (GraphException e)
        {
            Console.Error.WriteLine($"[{e.Code}] {e.Message}");
            return 1;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                                      or NotSupportedException or JsonException)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
    }

    private static int PrintUsage()
    {
        Console.Error.WriteLine(Usage);
        return 2;
    }

    private static void WriteNewFile(string path, string json)
    {
        string full = Path.GetFullPath(path);
        if (File.Exists(full)) throw new IOException($"Файл «{full}» уже существует.");
        string temp = Path.Combine(Path.GetDirectoryName(full)!, Guid.NewGuid().ToString("N") + ".tmp");
        bool created = false;
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                using var writer = new StreamWriter(stream, new UTF8Encoding(false, true));
                writer.Write(json);
            }
            File.Move(temp, full, overwrite: false);
            created = false;
        }
        finally
        {
            if (created) File.Delete(temp);
        }
    }
}
