using OpenBedside.Clinical;

namespace OpenBedside.Tests;

public class News2Tests
{
    private static readonly News2Input Normal = new(RespRate: 16, SpO2: 97, OnOxygen: false, Systolic: 120, HeartRate: 70, Alert: true, Temperature: 37.0);

    private static int Score(News2Input input, string component) => News2.Calculate(input).Components[component];

    [Theory]
    [InlineData(8, 3)] [InlineData(9, 1)] [InlineData(11, 1)] [InlineData(12, 0)]
    [InlineData(20, 0)] [InlineData(21, 2)] [InlineData(24, 2)] [InlineData(25, 3)]
    public void Respiration_rate_bands(double rr, int expected) => Assert.Equal(expected, Score(Normal with { RespRate = rr }, "Respiration rate"));

    [Theory]
    [InlineData(91, 3)] [InlineData(92, 2)] [InlineData(93, 2)] [InlineData(94, 1)] [InlineData(95, 1)] [InlineData(96, 0)]
    public void SpO2_scale_1_bands(double spo2, int expected) => Assert.Equal(expected, Score(Normal with { SpO2 = spo2 }, "SpO2"));

    [Theory]
    [InlineData(90, 3)] [InlineData(91, 2)] [InlineData(100, 2)] [InlineData(101, 1)] [InlineData(110, 1)]
    [InlineData(111, 0)] [InlineData(219, 0)] [InlineData(220, 3)]
    public void Systolic_bands(double sys, int expected) => Assert.Equal(expected, Score(Normal with { Systolic = sys }, "Systolic BP"));

    [Theory]
    [InlineData(40, 3)] [InlineData(41, 1)] [InlineData(50, 1)] [InlineData(51, 0)] [InlineData(90, 0)]
    [InlineData(91, 1)] [InlineData(110, 1)] [InlineData(111, 2)] [InlineData(130, 2)] [InlineData(131, 3)]
    public void Pulse_bands(double hr, int expected) => Assert.Equal(expected, Score(Normal with { HeartRate = hr }, "Pulse"));

    [Theory]
    [InlineData(35.0, 3)] [InlineData(35.1, 1)] [InlineData(36.0, 1)] [InlineData(36.1, 0)]
    [InlineData(38.0, 0)] [InlineData(38.1, 1)] [InlineData(39.0, 1)] [InlineData(39.1, 2)]
    public void Temperature_bands(double t, int expected) => Assert.Equal(expected, Score(Normal with { Temperature = t }, "Temperature"));

    [Fact]
    public void Charted_values_are_rounded_before_scoring()
    {
        Assert.Equal(0, Score(Normal with { RespRate = 20.4 }, "Respiration rate")); // charts as 20
        Assert.Equal(2, Score(Normal with { RespRate = 20.5 }, "Respiration rate")); // charts as 21
        Assert.Equal(1, Score(Normal with { Temperature = 38.05 }, "Temperature"));  // charts as 38.1
    }

    [Fact]
    public void Normal_observations_score_zero()
    {
        var r = News2.Calculate(Normal);
        Assert.Equal(0, r.Total);
        Assert.Equal(News2Risk.Low, r.Risk);
        Assert.Equal("Routine monitoring", r.ClinicalResponse);
    }

    [Fact]
    public void Single_red_parameter_is_low_medium()
    {
        var r = News2.Calculate(Normal with { Alert = false });
        Assert.Equal(3, r.Total);
        Assert.Equal(News2Risk.LowMedium, r.Risk);
    }

    [Fact]
    public void Aggregate_thresholds()
    {
        // 2 (RR 22) + 2 (oxygen) + 1 (temp 38.5) = 5 -> medium
        Assert.Equal(News2Risk.Medium, News2.Calculate(Normal with { RespRate = 22, OnOxygen = true, Temperature = 38.5 }).Risk);
        // sepsis picture: RR 26 (3) + HR 125 (2) + SBP 95 (2) + T 39.2 (2) = 9 -> high
        var high = News2.Calculate(Normal with { RespRate = 26, HeartRate = 125, Systolic = 95, Temperature = 39.2 });
        Assert.Equal(9, high.Total);
        Assert.Equal(News2Risk.High, high.Risk);
    }
}
