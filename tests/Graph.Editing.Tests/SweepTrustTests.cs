using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using Graph.Core;

namespace Graph.Editing.Tests;

internal static class SweepTrustTests
{
    public static void GridParetoAndDiagnostic()
    {
        string json = File.ReadAllText("examples/truss.json");
        var request = new SweepRequest(new[] { new SweepParameter("half", new[] { 30d, 50d }), new SweepParameter("rise", new[] { 10d, 20d }) },
            new[] { new SweepObjective("span"), new SweepObjective("rise", true) });
        var report = ParameterSweepService.Run(json, request);
        Check(report.Cases.Count == 4 && report.Cases.All(c => c.Valid));
        Check(report.Cases[0].Objectives["span"] == 60d && report.ParetoIndices.SequenceEqual(new[] { 1 }));
        Check(report.Table.Rows.Count == 4 && TableExchange.ParseCsv(TableExchange.ToCsv(report.Table)).Rows.Count == 4);
        using var xlsx = new MemoryStream();
        TableExchange.WriteXlsx(report.Table, xlsx);
        xlsx.Position = 0;
        Check(TableExchange.ReadXlsx(xlsx).Rows.Count == 4);
        Check(json == File.ReadAllText("examples/truss.json"));
        var oversized = request with { Parameters = new[] { new SweepParameter("half", Enumerable.Range(1, 20).Select(i => (double)i).ToArray()), new SweepParameter("rise", Enumerable.Range(1, 20).Select(i => (double)i).ToArray()) } };
        Reject("sweep_limit", () => ParameterSweepService.Run(json, oversized));
        Reject("invalid_sweep_parameter", () => ParameterSweepService.Run(json, request with { Parameters = new[] { new SweepParameter("span", new[] { 1d }) } }));
        var invalidRows = ParameterSweepService.Run(json, request with { Parameters = new[] { new SweepParameter("half", new[] { 0d, 30d }) } });
        Check(!invalidRows.Cases[0].Valid && invalidRows.Cases[0].Diagnostics[0].Code == "zero_length" && invalidRows.Cases[1].Valid);
        var invalidGraph = JsonNode.Parse(json)!;
        invalidGraph["nodes"]!.AsArray().Single(n => (string?)n!["id"] == "half")!["value"] = 0;
        string invalidJson = invalidGraph.ToJsonString();
        var diagnosis = GraphDiagnosticService.Diagnose(invalidJson, new SweepRepair("half", 30));
        Check(!diagnosis.Valid && diagnosis.RepairValidated == true && diagnosis.ProposedRepair?.NodeId == "half");
        Check(diagnosis.SourceSha256 != report.SourceSha256 && invalidGraph.ToJsonString() == invalidJson);
        var noRepair = GraphDiagnosticService.Diagnose(invalidJson, new SweepRepair("half", 0));
        Check(noRepair.RepairValidated == false && noRepair.ProposedRepair == null);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        try { ParameterSweepService.Run(json, request, cancel.Token); throw new Exception("Expected cancel"); }
        catch (OperationCanceledException) { }
    }

    public static void SeededLatinHypercube()
    {
        var source = JsonNode.Parse(File.ReadAllText("examples/truss.json"))!;
        source["nodes"]!.AsArray().Single(n => (string?)n!["id"] == "rise")!["type"] = "IntegerSlider";
        string json = source.ToJsonString();
        var request = new SweepRequest(new[] { new SweepParameter("half", Min: 1, Max: 9), new SweepParameter("rise", Min: 10, Max: 17) },
            new[] { new SweepObjective("span") }, "latinHypercube", 8, 17);
        var report = ParameterSweepService.Run(json, request);
        var repeat = ParameterSweepService.Run(json, request);
        Check(report.Cases.All(c => c.Valid) && report.Cases.Count == 8);
        Check(report.Cases.Select(c => c.Parameters["half"]).SequenceEqual(repeat.Cases.Select(c => c.Parameters["half"])));
        Check(report.Cases.Select(c => (int)Math.Floor(c.Parameters["half"] - 1)).Distinct().Count() == 8);
        Check(report.Cases.Select(c => c.Parameters["rise"]).OrderBy(x => x).SequenceEqual(Enumerable.Range(10, 8).Select(i => (double)i)));
        var manual = JsonNode.Parse(json)!;
        var nodes = manual["nodes"]!.AsArray();
        // A CAD input (disconnected from geometry) still must not run in a sweep.
        nodes.Add(JsonNode.Parse(@"{""id"":""handle"",""type"":""String"",""value"":""""}"));
        nodes.Add(JsonNode.Parse(@"{""id"":""cad"",""type"":""SelectEntity"",""inputs"":{""handle"":""handle""}}"));
        Reject("sweep_node_forbidden", () => ParameterSweepService.Run(manual.ToJsonString(), request));
    }

    public static void SignedPackageLifecycle()
    {
        string work = Path.Combine(Path.GetTempPath(), "nvp_signed_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            using var rsa = RSA.Create(2048);
            using var other = RSA.Create(2048);
            var policy = new PackageTrustPolicy(new Dictionary<string, string> { ["test-key"] = PublicKeyPem(rsa) });
            var wrongKey = new PackageTrustPolicy(new Dictionary<string, string> { ["test-key"] = PublicKeyPem(other) });
            byte[] archiveBytes = Encoding.UTF8.GetBytes("fixture ZIP bytes");
            string archiveHash = Convert.ToHexString(SHA256.HashData(archiveBytes)).ToLowerInvariant();
            byte[] index = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, packages = new[] {
                new { id = "nvp.signed.test", version = "1.0.0", url = "https://packages.example.test/nvp.zip", sha256 = archiveHash }
            }});
            string indexSignature = Convert.ToBase64String(rsa.SignData(PackageTrustPolicy.RegistrySigningPayload("test-key", index), HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
            var verifiedIndex = policy.VerifyRegistryIndex("test-key", index, indexSignature);
            Check(verifiedIndex.Packages.Count == 1);
            using (var archive = new MemoryStream(archiveBytes)) PackageTrustPolicy.VerifyArchive(archive, verifiedIndex.Packages[0]);
            using (var archive = new MemoryStream(new byte[] { 1, 2, 3 }))
                Reject("integrity_error", () => PackageTrustPolicy.VerifyArchive(archive, verifiedIndex.Packages[0]));
            Reject("invalid_package_signature", () => wrongKey.VerifyRegistryIndex("test-key", index, indexSignature));
            byte[] insecure = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(index).Replace("https://", "http://"));
            string insecureSignature = Convert.ToBase64String(rsa.SignData(PackageTrustPolicy.RegistrySigningPayload("test-key", insecure), HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
            Reject("invalid_package_signature", () => policy.VerifyRegistryIndex("test-key", insecure, insecureSignature));
            string src = Path.Combine(work, "source");
            Directory.CreateDirectory(src);
            string store = Path.Combine(work, "installed");
            var repo = new PackageRepository(store, "2.0.0", policy);
            MakePackage(src, rsa, "1.0.0");
            var signed = policy.VerifyDirectory(src);
            Check(signed.Manifest.Id == "nvp.signed.test" && signed.FileHashes.Count == 3);
            Reject("invalid_package_signature", () => wrongKey.VerifyDirectory(src));
            var untrusted = new PackageRepository(Path.Combine(work, "untrusted"));
            Reject("untrusted_signer", () => untrusted.Install(src, true));
            Reject("untrusted_source", () => repo.Install(src, false));
            Check(repo.Discover(src).Count == 1);
            var installed = repo.Install(src, true);
            Check(installed.SigningKeyId == "test-key" && repo.VerifyIntegrity(installed.Id));
            File.WriteAllText(Path.Combine(installed.InstalledDir, "dependency.dll"), "tampered");
            Reject("integrity_error", () => repo.VerifyIntegrity(installed.Id));
            Reject("untrusted_signer", () => new PackageRepository(store).VerifyIntegrity(installed.Id));
            File.Copy(Path.Combine(src, "dependency.dll"), Path.Combine(installed.InstalledDir, "dependency.dll"), true);
            Check(repo.VerifyIntegrity(installed.Id));
            File.WriteAllText(Path.Combine(src, "extra.dll"), "unsigned dependency");
            Reject("integrity_error", () => policy.VerifyDirectory(src));
            File.Delete(Path.Combine(src, "extra.dll"));
            File.AppendAllText(Path.Combine(src, PackageManifest.FileName), " ");
            Reject("integrity_error", () => policy.VerifyDirectory(src));
            MakePackage(src, rsa, "1.1.0");
            var newer = repo.Update(src, true);
            Check(newer.Version == "1.1.0" && repo.VerifyIntegrity(newer.Id));
            var rotated = new PackageTrustPolicy(new Dictionary<string, string> { ["test-key"] = PublicKeyPem(rsa), ["other-key"] = PublicKeyPem(other) });
            MakePackage(src, other, "1.2.0", "other-key");
            Reject("untrusted_signer", () => new PackageRepository(store, "2.0.0", rotated).Update(src, true));
            File.Delete(Path.Combine(src, PackageTrustPolicy.SignatureFileName));
            Reject("invalid_package_signature", () => repo.Install(src, true));
            Reject("invalid_package_signature", () => PackageTrustPolicy.SigningPayload("test-key", new Dictionary<string, string> {
                [PackageManifest.FileName] = new string('0', 64), ["../evil.dll"] = new string('0', 64) }));
        }
        finally { if (Directory.Exists(work)) Directory.Delete(work, recursive: true); }
    }

    private static string PublicKeyPem(RSA rsa) => "-----BEGIN PUBLIC KEY-----\n" +
        Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo(), Base64FormattingOptions.InsertLineBreaks) + "\n-----END PUBLIC KEY-----";

    private static void MakePackage(string path, RSA rsa, string version, string keyId = "test-key")
    {
        // No assembly execution: only the real signing and installation path is exercised.
        File.WriteAllText(Path.Combine(path, "entry.dll"), "fixture");
        File.WriteAllText(Path.Combine(path, "dependency.dll"), "fixture dependency");
        var manifest = new { schemaVersion = 1, id = "nvp.signed.test", name = "Signed", version,
            contractVersion = 1, entryAssembly = "entry.dll", sha256 = PackageManifest.ComputeFileSha256(Path.Combine(path, "entry.dll")) };
        File.WriteAllText(Path.Combine(path, PackageManifest.FileName), JsonSerializer.Serialize(manifest), new UTF8Encoding(false));
        var hashes = new[] { "entry.dll", "dependency.dll", PackageManifest.FileName }.ToDictionary(name => name,
            name => PackageManifest.ComputeFileSha256(Path.Combine(path, name)), StringComparer.Ordinal);
        var payload = PackageTrustPolicy.SigningPayload(keyId, hashes);
        string signature = Convert.ToBase64String(rsa.SignData(payload, HashAlgorithmName.SHA256, RSASignaturePadding.Pss));
        var envelope = new { schemaVersion = 1, keyId, algorithm = PackageTrustPolicy.Algorithm, files = hashes, signature };
        File.WriteAllText(Path.Combine(path, PackageTrustPolicy.SignatureFileName), JsonSerializer.Serialize(envelope), new UTF8Encoding(false));
    }

    private static void Check(bool ok) { if (!ok) throw new Exception("Sweep/trust assertion failed."); }
    private static void Reject(string code, Action action)
    {
        try { action(); throw new Exception("Expected " + code); }
        catch (GraphException ex) when (ex.Code == code) { }
    }
}
