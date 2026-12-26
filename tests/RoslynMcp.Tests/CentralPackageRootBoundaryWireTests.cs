using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// Published shape of the stable package tools when a file they would read is outside the
/// configured roots, observed on raw frames in both protocol eras. Every fixture is synthetic.
/// </summary>
[TestClass]
public sealed class CentralPackageRootBoundaryWireTests : TestBase
{
    private const string OutsideText = "outside the configured roots";
    private const string OuterVersion = "9.8.7";

    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    // Breaks when an outside file is read or diffed, a declared id is answered "not found", or a
    // skipped path goes unreported.
    [TestMethod]
    [DataRow("2025-11-25")]
    [DataRow("2026-07-28")]
    public async Task CentralPackageTools_Report_Skipped_And_Unsupported_Declarations(string era)
    {
        var root = Path.Combine(TestTempRoot.Current, "central-wire-" + Guid.NewGuid().ToString("N"));
        var link = Path.Combine(root, "repo", "linked");
        try
        {
            Write(root, "Directory.Packages.props", $"""
                <Project>
                  <PropertyGroup><ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally></PropertyGroup>
                  <ItemGroup><PackageVersion Include="Outer.Package" Version="{OuterVersion}" /></ItemGroup>
                  <Import Project="repo/Versions.props" />
                </Project>
                """);
            Write(root, "repo/Versions.props", """
                <Project>
                  <ItemGroup>
                    <PackageVersion Include="List.Package;List.Other" Version="1.0.0" />
                    <PackageVersion Include="Twice.Package" Version="1.0.0" />
                    <PackageVersion Update="Twice.Package" Version="2.0.0" />
                    <PackageVersion Include="Single.Package" Version="1.0.0" />
                  </ItemGroup>
                </Project>
                """);
            Write(root, "repo/App/App.csproj", Project());
            Write(root, "repo/App/Code.cs", "public sealed class Code {}\n");
            Write(root, "repo/Repo.slnx", "<Solution>\n  <Project Path=\"App/App.csproj\" />\n</Solution>\n");
            Write(root, "external/LinkedConsumer.csproj",
                "<Project><ItemGroup><PackageReference Include=\"Single.Package\" /></ItemGroup></Project>");
            if (OperatingSystem.IsWindows())
                WindowsDirectoryJunction.Create(link, Path.Combine(root, "external"));
            else
                Directory.CreateSymbolicLink(link, Path.Combine(root, "external"));

            var requests = new ConcurrentQueue<string>();
            await using var harness = await ProductionParityMcpHarness.CreateAsync("central-package-roots", era, services =>
            {
                services.AddSingleton(new SecurityOptions { SanctionedRoots = [Path.Combine(root, "repo")] });
                services.AddMcpServer().WithMessageFilters(filters => filters.AddIncomingFilter(next => async (context, ct) =>
                {
                    requests.Enqueue(JsonSerializer.Serialize(context.JsonRpcMessage, McpJsonUtilities.DefaultOptions));
                    await next(context, ct);
                }));
            });

            async Task<JsonObject> CallAsync(string label, string tool, Dictionary<string, object?> arguments)
            {
                var sent = requests.Count;
                var received = harness.RawServerMessages.Count;
                var result = await harness.Client.CallToolAsync(tool, arguments, cancellationToken: CancellationToken.None);
                foreach (var frame in requests.Skip(sent).Where(f => f.Contains("tools/call", StringComparison.Ordinal)))
                    Console.WriteLine($"OBSERVED-REQUEST era={era} case={label} frame={frame}");
                foreach (var frame in harness.RawServerMessages.Skip(received).Where(f => f.Contains("\"result\"", StringComparison.Ordinal) || f.Contains("\"error\"", StringComparison.Ordinal)))
                    Console.WriteLine($"OBSERVED-RESPONSE era={era} case={label} frame={frame}");
                var text = result.Content.OfType<TextContentBlock>().Single().Text;
                var payload = JsonNode.Parse(text)!.AsObject();
                payload["isError"] = result.IsError == true;
                return payload;
            }

            var loaded = await CallAsync("load", "workspace_load", new()
            {
                ["path"] = Path.Combine(root, "repo", "Repo.slnx"),
                ["autoRestore"] = false,
            });
            var workspaceId = loaded["workspaceId"]!.GetValue<string>();
            Task<JsonObject> RemoveAsync(string label, string packageId) => CallAsync(
                label, "remove_central_package_version_preview",
                new() { ["workspaceId"] = workspaceId, ["packageId"] = packageId });

            var outer = await RemoveAsync("outer", "Outer.Package");
            var list = await RemoveAsync("list", "List.Package");
            var twice = await RemoveAsync("twice", "Twice.Package");
            var absent = await RemoveAsync("absent", "Absent.Package");
            var linked = await RemoveAsync("linked-consumer", "Single.Package");
            foreach (var reply in new[] { outer, list, twice, absent, linked })
            {
                Assert.IsFalse(reply["isError"]!.GetValue<bool>(), reply.ToJsonString());
            }

            foreach (var (reply, reason) in new[] { (outer, OutsideText), (list, "not a literal"), (twice, "more than once") })
            {
                Assert.AreEqual(string.Empty, reply["previewToken"]!.GetValue<string>(), reply.ToJsonString());
                Assert.IsEmpty(reply["changes"]!.AsArray(), reply.ToJsonString());
                StringAssert.Contains(reply["guidanceMessage"]?.GetValue<string>() ?? string.Empty, reason);
                Assert.IsFalse(reply.ToJsonString().Contains(OuterVersion, StringComparison.Ordinal), reply.ToJsonString());
            }

            StringAssert.Contains(absent["description"]!.GetValue<string>(), "was not found");
            StringAssert.Contains(Warnings(absent), OutsideText);
            Assert.AreNotEqual(string.Empty, linked["previewToken"]!.GetValue<string>(), linked.ToJsonString());
            Assert.IsFalse(Warnings(linked).Contains("LinkedConsumer", StringComparison.Ordinal), Warnings(linked));
            StringAssert.Contains(Warnings(linked), OutsideText);
        }
        finally
        {
            // The link goes first so the recursive delete never walks through it.
            if (Directory.Exists(link))
                Directory.Delete(link);
            TestFixtureFileSystem.DeleteDirectoryIfExists(root);
        }
    }

    private static string Warnings(JsonObject reply) =>
        reply["warnings"] is JsonArray warnings ? string.Join('\n', warnings.Select(w => w!.GetValue<string>())) : string.Empty;

    private static string Project() =>
        "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>\n</Project>\n";

    private static void Write(string root, string relative, string content)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
