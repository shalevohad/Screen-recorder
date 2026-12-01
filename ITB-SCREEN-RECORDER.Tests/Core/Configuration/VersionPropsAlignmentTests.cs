// ==========================================
// File: ITB-SCREEN-RECORDER.Tests/Core/Configuration/VersionPropsAlignmentTests.cs
// ==========================================
using System;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace ITB_SCREEN_RECORDER.Tests.Core.Configuration;

/// <summary>
/// Ensures Version.props is the single source of truth across all .NET assemblies,
/// feature manifests, and client packages.
/// </summary>
public class VersionPropsAlignmentTests
{
    private static string ResolveRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Version.props")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Version.props in any parent directory.");
    }

    private static string ReadSystemVersionFromProp(string xi_repoRoot)
    {
        string propPath = Path.Combine(xi_repoRoot, "Version.props");
        Assert.True(File.Exists(propPath), $"Missing Version.props at '{propPath}'");
        string xml = File.ReadAllText(propPath);
        Match match = Regex.Match(xml, @"<SystemVersion[^>]*>(\d+\.\d+\.\d+)</SystemVersion>");
        Assert.True(match.Success, "Version.props must contain a valid 3-part SemVer <SystemVersion>.");
        return match.Groups[1].Value;
    }

    [Fact]
    public void AllSolutionAssemblies_InheritExactVersionFromVersionProp()
    {
        string repoRoot = ResolveRepoRoot();
        string expectedVersion = ReadSystemVersionFromProp(repoRoot);

        Assembly[] assemblies =
        {
            typeof(ITB_SCREEN_RECORDER.Core.Configuration.AppConfig).Assembly,
            typeof(ITB_SCREEN_RECORDER.Server.Program).Assembly,
            typeof(ITB_SCREEN_RECORDER.Features.Extractor.Services.ExtractorService).Assembly,
            typeof(ITB_SCREEN_RECORDER.Features.ExtractorAdvanced.Services.AdvancedExtractorService).Assembly
        };

        foreach (Assembly asm in assemblies)
        {
            string? asmVer3 = asm.GetName().Version?.ToString(3);
            Assert.Equal(expectedVersion, asmVer3);
        }
    }

    [Theory]
    [InlineData("ITB-SCREEN-RECORDER.Server/ClientApp/package.json")]
    [InlineData("Features/Extractor/ITB-SCREEN-RECORDER.Features.Extractor/Client/package.json")]
    [InlineData("Features/Extractor/ITB-SCREEN-RECORDER.Features.Extractor/feature.json")]
    [InlineData("Features/ExtractorAdvanced/ITB-SCREEN-RECORDER.Features.ExtractorAdvanced/Client/package.json")]
    [InlineData("Features/ExtractorAdvanced/ITB-SCREEN-RECORDER.Features.ExtractorAdvanced/feature.json")]
    public void ClientAndFeatureManifests_MatchSystemVersionInVersionProp(string xi_relativePath)
    {
        string repoRoot = ResolveRepoRoot();
        string expectedVersion = ReadSystemVersionFromProp(repoRoot);

        string fullPath = Path.Combine(repoRoot, xi_relativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(fullPath), $"Missing manifest: {fullPath}");

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(fullPath));
        Assert.True(doc.RootElement.TryGetProperty("version", out JsonElement versionEl));
        Assert.Equal(expectedVersion, versionEl.GetString());
    }

    [Theory]
    [InlineData("ITB-SCREEN-RECORDER.Core/appsettings.Windows.json")]
    [InlineData("ITB-SCREEN-RECORDER.Core/appsettings.Linux.json")]
    [InlineData("ITB-SCREEN-RECORDER.Server/appsettings.Windows.json")]
    [InlineData("ITB-SCREEN-RECORDER.Server/appsettings.Linux.json")]
    public void AllAppSettingsFiles_AreSyntacticallyValidJsonObjects(string xi_relativePath)
    {
        string repoRoot = ResolveRepoRoot();
        string fullPath = Path.Combine(repoRoot, xi_relativePath.Replace('/', Path.DirectorySeparatorChar));
        Assert.True(File.Exists(fullPath), $"Missing appsettings file: {fullPath}");

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(fullPath));
        Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
    }
}
