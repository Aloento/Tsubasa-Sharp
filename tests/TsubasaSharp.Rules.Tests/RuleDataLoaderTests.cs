using System.Net;
using Xunit;

namespace TsubasaSharp.Rules.Tests;

public sealed class RuleDataLoaderTests
{
    [Fact]
    public void LoadBundle_LoadsCheckedInMainstreamDatasets()
    {
        string manifestPath = Path.Combine(FindRepoRoot(), "data", "rule-data", "manifest.json");
        RuleDataBundle bundle = RuleDataLoader.LoadBundle(manifestPath);

        GeoIpDataset geoIp = Assert.Single(bundle.GeoIpDatasets);
        GeoSiteDataset geoSite = Assert.Single(bundle.GeoSiteDatasets);
        Assert.Equal("metacubex-geoip-lite", geoIp.Metadata.Name);
        Assert.Equal(15642, geoIp.Entries.Count);
        Assert.True(geoIp.Matches("CN", IPAddress.Parse("223.5.5.5")));
        Assert.False(geoIp.Matches("CN", IPAddress.Parse("8.8.8.8")));
        Assert.Equal("v2fly-geosite", geoSite.Metadata.Name);
        Assert.Equal(114979, geoSite.Entries.Count);
        Assert.Equal(1548, geoSite.Entries.Select(e => e.Site).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.True(geoSite.ContainsSite("GOOGLE"));
        Assert.True(geoSite.Matches("google", "www.google.com"));
        Assert.True(geoSite.ContainsSite("CATEGORY-AI-!CN"));
        Assert.Equal(4, bundle.RuleSets.Count);
        Assert.Equal(new[] { "metacubex-ads", "metacubex-private-domain", "metacubex-cn-ip", "metacubex-private-ip" },
            bundle.RuleSets.Select(s => s.Metadata.Name));
        Assert.Equal(910, bundle.RuleSets[0].Entries.Count);
        Assert.Equal(132, bundle.RuleSets[1].Entries.Count);
        Assert.Equal(5404, bundle.RuleSets[2].Entries.Count);
        Assert.Equal(28, bundle.RuleSets[3].Entries.Count);
        Assert.Equal(64, bundle.ManifestSha256.Length);
        Assert.True(File.Exists(manifestPath));
    }

    [Fact]
    public void BundleOptions_AreBundleOnlyByDefault_AndMergeWithBaseline()
    {
        RuleDataBundle bundle = RuleDataLoader.LoadBundle(Path.Combine(FindRepoRoot(), "data", "rule-data", "manifest.json"));
        RuleEngineOptions bundleOnly = bundle.ToRuleEngineOptions();
        Assert.Single(bundleOnly.GeoIpDatasets);
        Assert.Single(bundleOnly.GeoSiteDatasets);
        Assert.Equal(4, bundleOnly.RuleSets.Count);
        Assert.Same(bundle.GeoIpDatasets[0], bundleOnly.GeoIpDatasets[0]);

        RuleEngineOptions baseline = RuleEngineOptions.Default;
        RuleEngineOptions merged = bundle.ToRuleEngineOptions(baseline);
        Assert.Equal(baseline.GeoIpDatasets.Count + 1, merged.GeoIpDatasets.Count);
        Assert.Equal(baseline.GeoSiteDatasets.Count + 1, merged.GeoSiteDatasets.Count);
        Assert.Equal(baseline.RuleSets.Count + 4, merged.RuleSets.Count);

        RuleEngine engine = TestEngines.Compile(
            "RULE GEOSITE,GOOGLE,REJECT\nRULE RULE-SET,metacubex-ads,REJECT\nRULE GEOIP,CN,DIRECT\nRULE MATCH,DIRECT", merged);
        Assert.Equal(MatchOutcome.Reject, engine.Match(RuleMatchContext.FromDomain("www.google.com")).Outcome);
    }

    [Fact]
    public void LoadBundle_RejectsTamperedManifestAndData()
    {
        string directory = Path.Combine(Path.GetTempPath(), "tsubasa-rule-loader-test-" + Guid.NewGuid().ToString("N"));
        string sourceDirectory = Path.Combine(FindRepoRoot(), "data", "rule-data");
        try
        {
            CopyDirectory(sourceDirectory, directory);
            string manifest = Path.Combine(directory, "manifest.json");
            string original = File.ReadAllText(manifest);
            const string from = "\"entryCount\": 114979";
            Assert.Contains(from, original);
            File.WriteAllText(manifest, original.Replace(from, "\"entryCount\": 114978"));
            Assert.Throws<RuleDatasetException>(() => RuleDataLoader.LoadBundle(manifest));

            File.WriteAllText(manifest, original);
            string geoSite = Path.Combine(directory, "geosite-v2fly.tsv");
            string data = File.ReadAllText(geoSite);
            File.WriteAllText(geoSite, data + "S\ttampered.example\texample.test\n");
            Assert.Throws<RuleDatasetException>(() => RuleDataLoader.LoadBundle(manifest));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static string FindRepoRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "data", "rule-data", "manifest.json")))
                return current.FullName;
            current = current.Parent;
        }
        throw new Xunit.Sdk.XunitException("Could not locate repository data/rule-data/manifest.json from " + AppContext.BaseDirectory);
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        foreach (string child in Directory.EnumerateDirectories(source))
            CopyDirectory(child, Path.Combine(destination, Path.GetFileName(child)));
    }
}
