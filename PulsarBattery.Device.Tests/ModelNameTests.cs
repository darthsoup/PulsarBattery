using PulsarBattery.Models;
using PulsarBattery.Services;

namespace PulsarBattery.Device.Tests;

public sealed class ModelNameTests
{
    /// <summary>The spelling of cMouse V1.31, which releases up to 0.6.1 stored with readings and settings.</summary>
    public static TheoryData<byte, string> EarlierNames { get; } = new()
    {
        { 12, "X2 CrazyLight T1 Edition(Red)" },
        { 13, "X2 CrazyLight T1 Edition(Black)" },
        { 70, "X2 CrazyLight Medium(White)" },
        { 73, "X3 CrazyLight Medium(White)" },
        { 80, "X2 CrazyLightThe Finals Edition Black (Medium)" },
        { 95, "X2 CrazyLight Pokemon Mew-Two FF Edtion (mini)" },
        { 96, "X2 Crazylight  PRX Pacific Gold Edition (mini)" },
        { 97, "X2H Crazylight  BadseedTech Edition (mini)" },
        { 98, "X2H Crazylight  BadseedTech Edition (Medium)" },
        { 102, "X3 CrazyLight(Mini/Desert)" },
        { 103, "X3 CrazyLight Medium(Desert)" },
        { 104, "X3 LHD CrazyLight Medium(Desert)" },
        { 105, "X2N CrazyLight(Mini/Ocean)" },
        { 106, "X2N CrazyLight Medium(Ocean)" },
    };

    [Theory]
    [MemberData(nameof(EarlierNames))]
    public void AnEarlierNameBecomesTheOneThatTheMouseReportsToday(byte mid, string earlier)
    {
        Assert.True(CmouseDeviceCatalog.TryGet(CmouseDeviceCatalog.Cid, mid, out var profile));
        Assert.NotEqual(earlier, profile.Model);
        Assert.Equal(profile.Model, ModelName.Correct(earlier));
    }

    [Fact]
    public void EveryNameOfTodayStaysAsItIs()
    {
        var names = CmouseDeviceCatalog.Profiles.Select(profile => profile.Model)
            .Concat(DeviceRegistry.CreateBackends().Select(backend => backend.Name));

        Assert.All(names, name => Assert.Equal(name, ModelName.Correct(name)));
    }

    [Fact]
    public void TheTwoT1EditionsKeepTheirOwnPictures()
    {
        Assert.Contains("_Red_", Picture(12));
        Assert.Contains("_Black_", Picture(13));

        static string Picture(byte mid)
        {
            Assert.True(CmouseDeviceCatalog.TryGet(CmouseDeviceCatalog.Cid, mid, out var profile));
            return DeviceImageService.GetOfficialImage(profile.Model)!.AbsoluteUri;
        }
    }
}
