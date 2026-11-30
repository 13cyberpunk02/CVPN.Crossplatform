using CVPN.ViewModels;

namespace CVPN.Tests;

public class TrafficMeterTests
{
    [Theory]
    [InlineData(0, "00:00:00")]
    [InlineData(59, "00:00:59")]
    [InlineData(3_661, "01:01:01")]
    // Через сутки часы не обнуляются: раньше 25 часов показывались как 01:00:00
    [InlineData(25 * 3_600, "25:00:00")]
    [InlineData(100 * 3_600 + 5, "100:00:05")]
    public void Uptime_counts_hours_past_a_day(int seconds, string expected) =>
        Assert.Equal(expected, TrafficMeter.FormatUptime(TimeSpan.FromSeconds(seconds)));
}
