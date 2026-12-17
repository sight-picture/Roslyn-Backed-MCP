using RoslynMcp.Core.Models;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class CentralPackageEvaluatedPolicyTests : TestBase
{
    [ClassInitialize]
    public static void ClassInit(TestContext _) => InitializeServices();

    [ClassCleanup]
    public static void ClassCleanup() => DisposeServices();

    [TestMethod]
    public async Task GetNuGetDependencies_ImportedConditionalAndPropertyExpandedCentralVersions_ResolvesActivePolicy()
    {
        var root = CreateTempDirectory("cpm-imported-policy");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "eng"));
            Directory.CreateDirectory(Path.Combine(root, "App"));
            Directory.CreateDirectory(Path.Combine(root, "NoCpm"));

            File.WriteAllText(
                Path.Combine(root, "eng", "CentralVersions.props"),
                """
                <Project>
                  <PropertyGroup>
                    <JsonVer>13.0.3</JsonVer>
                    <LogVer>8.0.0</LogVer>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageVersion Include="Newtonsoft.Json" Version="$(JsonVer)" />
                    <PackageVersion Include="Microsoft.Extensions.Logging.Abstractions" Version="7.0.0" />
                    <PackageVersion Update="Microsoft.Extensions.Logging.Abstractions" Version="$(LogVer)" />
                  </ItemGroup>
                </Project>
                """);

            File.WriteAllText(
                Path.Combine(root, "Directory.Packages.props"),
                """
                <Project>
                  <PropertyGroup>
                    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                  </PropertyGroup>
                  <Import Project="eng/CentralVersions.props" />
                </Project>
                """);

            File.WriteAllText(
                Path.Combine(root, "App", "App.csproj"),
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Newtonsoft.Json" />
                    <PackageReference Include="Microsoft.Extensions.Logging.Abstractions" />
                  </ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(root, "App", "App.cs"), "namespace App; public sealed class C {}");

            File.WriteAllText(
                Path.Combine(root, "NoCpm", "NoCpm.csproj"),
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <ManagePackageVersionsCentrally>false</ManagePackageVersionsCentrally>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Newtonsoft.Json" Version="13.0.1" />
                  </ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(root, "NoCpm", "NoCpm.cs"), "namespace NoCpm; public sealed class D {}");

            var slnxPath = Path.Combine(root, "Policy.slnx");
            File.WriteAllText(
                slnxPath,
                """
                <Solution>
                  <Project Path="App/App.csproj" />
                  <Project Path="NoCpm/NoCpm.csproj" />
                </Solution>
                """);

            var loaded = await WorkspaceManager.LoadAsync(slnxPath, CancellationToken.None);
            try
            {
                var result = await NuGetDependencyService.GetNuGetDependenciesAsync(loaded.WorkspaceId, CancellationToken.None);

                var app = result.Projects.Single(p => p.ProjectName == "App");
                var jsonRef = app.PackageReferences.Single(p => p.PackageId == "Newtonsoft.Json");
                Assert.AreEqual("centrally-managed", jsonRef.Version);
                Assert.AreEqual("13.0.3", jsonRef.ResolvedCentralVersion,
                    "Imported and property-expanded PackageVersion must resolve to 13.0.3.");

                var logRef = app.PackageReferences.Single(p => p.PackageId == "Microsoft.Extensions.Logging.Abstractions");
                Assert.AreEqual("centrally-managed", logRef.Version);
                Assert.AreEqual("8.0.0", logRef.ResolvedCentralVersion,
                    "PackageVersion Update in imported props must override the earlier version.");

                var noCpm = result.Projects.Single(p => p.ProjectName == "NoCpm");
                var noCpmRef = noCpm.PackageReferences.Single(p => p.PackageId == "Newtonsoft.Json");
                Assert.AreEqual("13.0.1", noCpmRef.Version);
                Assert.IsNull(noCpmRef.ResolvedCentralVersion);
            }
            finally
            {
                WorkspaceManager.Close(loaded.WorkspaceId);
            }
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(root);
        }
    }

    [TestMethod]
    public async Task GetNuGetDependencies_VersionOverride_ReportsOverriddenVersion_UnlessCentralOverrideDisabled()
    {
        var root = CreateTempDirectory("cpm-version-override");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "OverrideAllowed"));
            Directory.CreateDirectory(Path.Combine(root, "OverrideDisabled"));

            File.WriteAllText(
                Path.Combine(root, "Directory.Packages.props"),
                """
                <Project>
                  <PropertyGroup>
                    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageVersion Include="Newtonsoft.Json" Version="13.0.3" />
                  </ItemGroup>
                </Project>
                """);

            File.WriteAllText(
                Path.Combine(root, "OverrideAllowed", "OverrideAllowed.csproj"),
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Newtonsoft.Json" VersionOverride="13.0.1" />
                  </ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(root, "OverrideAllowed", "A.cs"), "namespace OverrideAllowed; public sealed class A {}");

            File.WriteAllText(
                Path.Combine(root, "OverrideDisabled", "OverrideDisabled.csproj"),
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <CentralPackageVersionOverrideEnabled>false</CentralPackageVersionOverrideEnabled>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Newtonsoft.Json" VersionOverride="13.0.1" />
                  </ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(root, "OverrideDisabled", "B.cs"), "namespace OverrideDisabled; public sealed class B {}");

            var slnxPath = Path.Combine(root, "Override.slnx");
            File.WriteAllText(
                slnxPath,
                """
                <Solution>
                  <Project Path="OverrideAllowed/OverrideAllowed.csproj" />
                  <Project Path="OverrideDisabled/OverrideDisabled.csproj" />
                </Solution>
                """);

            var loaded = await WorkspaceManager.LoadAsync(slnxPath, CancellationToken.None);
            try
            {
                var result = await NuGetDependencyService.GetNuGetDependenciesAsync(loaded.WorkspaceId, CancellationToken.None);

                var allowed = result.Projects.Single(p => p.ProjectName == "OverrideAllowed");
                var allowedRef = allowed.PackageReferences.Single(p => p.PackageId == "Newtonsoft.Json");
                Assert.AreEqual("13.0.1", allowedRef.Version,
                    "VersionOverride must be reported as the effective package version when CentralPackageVersionOverrideEnabled is not false.");

                var disabled = result.Projects.Single(p => p.ProjectName == "OverrideDisabled");
                var disabledRef = disabled.PackageReferences.Single(p => p.PackageId == "Newtonsoft.Json");
                Assert.AreEqual("centrally-managed", disabledRef.Version,
                    "When CentralPackageVersionOverrideEnabled is false, VersionOverride must not override the central version.");
                Assert.AreEqual("13.0.3", disabledRef.ResolvedCentralVersion);
            }
            finally
            {
                WorkspaceManager.Close(loaded.WorkspaceId);
            }
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(root);
        }
    }

    [TestMethod]
    public async Task GetNuGetDependencies_SeparatelyConfiguredSessions_AndMultiTargetInnerTfms_IsolateCentralVersions()
    {
        var root = CreateTempDirectory("cpm-sessions-mtf");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "Multi"));

            File.WriteAllText(
                Path.Combine(root, "Directory.Packages.props"),
                """
                <Project>
                  <PropertyGroup>
                    <ManagePackageVersionsCentrally>true</ManagePackageVersionsCentrally>
                  </PropertyGroup>
                  <ItemGroup Condition="'$(Configuration)' == 'Release'">
                    <PackageVersion Include="Newtonsoft.Json" Version="13.0.3" />
                  </ItemGroup>
                  <ItemGroup Condition="'$(Configuration)' != 'Release'">
                    <PackageVersion Include="Newtonsoft.Json" Version="13.0.1" />
                  </ItemGroup>
                  <ItemGroup Condition="'$(TargetFramework)' == 'net9.0'">
                    <PackageVersion Include="System.Memory" Version="4.5.5" />
                  </ItemGroup>
                  <ItemGroup Condition="'$(TargetFramework)' == 'net10.0'">
                    <PackageVersion Include="System.Memory" Version="4.6.0" />
                  </ItemGroup>
                </Project>
                """);

            File.WriteAllText(
                Path.Combine(root, "Multi", "Multi.csproj"),
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFrameworks>net10.0;net9.0</TargetFrameworks>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Newtonsoft.Json" />
                    <PackageReference Include="System.Memory" />
                  </ItemGroup>
                </Project>
                """);
            File.WriteAllText(Path.Combine(root, "Multi", "M.cs"), "namespace Multi; public sealed class M {}");

            var slnxPath = Path.Combine(root, "Multi.slnx");
            File.WriteAllText(
                slnxPath,
                """
                <Solution>
                  <Project Path="Multi/Multi.csproj" />
                </Solution>
                """);

            var debugLoaded = await WorkspaceManager.LoadAsync(
                slnxPath,
                EvictPolicy.Lru,
                globalProperties: new Dictionary<string, string> { ["Configuration"] = "Debug" },
                CancellationToken.None);
            var releaseLoaded = await WorkspaceManager.LoadAsync(
                slnxPath,
                EvictPolicy.Lru,
                globalProperties: new Dictionary<string, string> { ["Configuration"] = "Release" },
                CancellationToken.None);
            try
            {
                var debugResult = await NuGetDependencyService.GetNuGetDependenciesAsync(debugLoaded.WorkspaceId, CancellationToken.None);
                var releaseResult = await NuGetDependencyService.GetNuGetDependenciesAsync(releaseLoaded.WorkspaceId, CancellationToken.None);

                Assert.IsTrue(debugResult.Projects.Count >= 2, "Multi-target solution should expose one project entry per TFM.");

                foreach (var proj in debugResult.Projects)
                {
                    var json = proj.PackageReferences.Single(p => p.PackageId == "Newtonsoft.Json");
                    Assert.AreEqual("13.0.1", json.ResolvedCentralVersion,
                        $"Debug session project {proj.ProjectName} must resolve Debug central version 13.0.1.");
                }

                foreach (var proj in releaseResult.Projects)
                {
                    var json = proj.PackageReferences.Single(p => p.PackageId == "Newtonsoft.Json");
                    Assert.AreEqual("13.0.3", json.ResolvedCentralVersion,
                        $"Release session project {proj.ProjectName} must resolve Release central version 13.0.3.");
                }

                var net9Proj = debugResult.Projects.Single(p => p.ProjectName.Contains("net9.0", StringComparison.OrdinalIgnoreCase));
                var net10Proj = debugResult.Projects.Single(p => p.ProjectName.Contains("net10.0", StringComparison.OrdinalIgnoreCase));

                Assert.AreEqual("4.5.5", net9Proj.PackageReferences.Single(p => p.PackageId == "System.Memory").ResolvedCentralVersion);
                Assert.AreEqual("4.6.0", net10Proj.PackageReferences.Single(p => p.PackageId == "System.Memory").ResolvedCentralVersion);
            }
            finally
            {
                WorkspaceManager.Close(debugLoaded.WorkspaceId);
                WorkspaceManager.Close(releaseLoaded.WorkspaceId);
            }
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(root);
        }
    }

    private string CreateTempDirectory(string prefix)
    {
        var path = Path.Combine(TestTempRoot.Current, prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
