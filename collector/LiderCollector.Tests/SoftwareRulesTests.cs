using LiderCollector.Modules;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LiderCollector.Tests;

/// <summary>Software inventory rules (fixtures) and the real read on this machine.</summary>
public class SoftwareRulesTests
{
    [Fact]
    public void Only_real_user_profile_sids_are_user_hives()
    {
        Assert.True(SoftwareRules.IsUserSid("S-1-5-21-1004336348-1177238915-682003330-1001"));
        Assert.False(SoftwareRules.IsUserSid("S-1-5-21-1004336348-1177238915-682003330-1001_Classes"));
        Assert.False(SoftwareRules.IsUserSid("S-1-5-18")); Assert.False(SoftwareRules.IsUserSid("S-1-5-19")); Assert.False(SoftwareRules.IsUserSid(".DEFAULT")); Assert.False(SoftwareRules.IsUserSid(null));
    }

    [Fact]
    public void Updates_and_hotfixes_are_system_components_ordinary_products_are_not()
    {
        Assert.True(SoftwareRules.IsSystemComponent(1, null, null));
        Assert.True(SoftwareRules.IsSystemComponent(0, "Microsoft Office 365", null));               // an update of another product
        Assert.True(SoftwareRules.IsSystemComponent(0, null, "Security Update")); Assert.True(SoftwareRules.IsSystemComponent(0, null, "Hotfix")); Assert.True(SoftwareRules.IsSystemComponent(0, null, "Service Pack"));
        Assert.False(SoftwareRules.IsSystemComponent(0, null, null)); Assert.False(SoftwareRules.IsSystemComponent(0, "", "Application"));
    }

    [Fact]
    public void The_same_product_is_one_entry_regardless_of_case_and_spaces()
    {
        Assert.Equal(SoftwareRules.DedupeKey("7-Zip 24.08", "24.08", "Igor Pavlov"), SoftwareRules.DedupeKey(" 7-zip 24.08 ", "24.08 ", "igor pavlov"));
        Assert.NotEqual(SoftwareRules.DedupeKey("App", "1.0", "V"), SoftwareRules.DedupeKey("App", "2.0", "V"));
    }

    [Fact]
    public async Task The_real_read_on_this_machine_returns_software_and_a_report_that_names_its_sources()
    {
        var m = new SoftwareModule(NullLogger<SoftwareModule>.Instance);
        var res = await m.RunAsync(CancellationToken.None) as SoftwareModule.SoftwarePayload;
        Assert.NotNull(res); Assert.NotEmpty(res!.Items);
        Assert.NotNull(m.LastReport); Assert.Contains("HKLM64", m.LastReport!.Sources.Keys); Assert.Contains("LoadedUserProfiles", m.LastReport.Sources.Keys);
        Assert.Contains(res.Items, i => i.Architecture == "x86" || i.Architecture == "x64");
        Assert.All(res.Items, i => Assert.False(string.IsNullOrWhiteSpace(i.Name)));
    }
}
