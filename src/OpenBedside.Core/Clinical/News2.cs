namespace OpenBedside.Clinical;

public enum News2Risk { Low, LowMedium, Medium, High }

public sealed record News2Input(
    double RespRate,
    double SpO2,
    bool OnOxygen,
    double Systolic,
    double HeartRate,
    bool Alert,
    double Temperature);

public sealed record News2Result(int Total, IReadOnlyDictionary<string, int> Components, News2Risk Risk)
{
    public bool AnySingleParameterThree => Components.Values.Any(v => v == 3);

    public string ClinicalResponse => Risk switch
    {
        News2Risk.High => "Emergency assessment by a critical-care team",
        News2Risk.Medium => "Urgent review by a clinician",
        News2Risk.LowMedium => "Urgent ward-based review (single parameter scored 3)",
        _ => Total == 0 ? "Routine monitoring" : "Ward-based response; increase monitoring",
    };
}

/// <summary>
/// National Early Warning Score 2 (Royal College of Physicians, 2017), SpO2 scale 1.
/// Inputs are rounded the way they would be charted (whole numbers; temperature to 0.1 °C).
/// Educational implementation — not validated for clinical use.
/// </summary>
public static class News2
{
    public static News2Result Calculate(News2Input v)
    {
        int rr = (int)Math.Round(v.RespRate, MidpointRounding.AwayFromZero);
        int spo2 = (int)Math.Round(v.SpO2, MidpointRounding.AwayFromZero);
        int sys = (int)Math.Round(v.Systolic, MidpointRounding.AwayFromZero);
        int hr = (int)Math.Round(v.HeartRate, MidpointRounding.AwayFromZero);
        double temp = Math.Round(v.Temperature, 1, MidpointRounding.AwayFromZero);

        var c = new Dictionary<string, int>
        {
            ["Respiration rate"] = rr switch { <= 8 => 3, <= 11 => 1, <= 20 => 0, <= 24 => 2, _ => 3 },
            ["SpO2"] = spo2 switch { <= 91 => 3, <= 93 => 2, <= 95 => 1, _ => 0 },
            ["Air or oxygen"] = v.OnOxygen ? 2 : 0,
            ["Systolic BP"] = sys switch { <= 90 => 3, <= 100 => 2, <= 110 => 1, <= 219 => 0, _ => 3 },
            ["Pulse"] = hr switch { <= 40 => 3, <= 50 => 1, <= 90 => 0, <= 110 => 1, <= 130 => 2, _ => 3 },
            ["Consciousness"] = v.Alert ? 0 : 3,
            ["Temperature"] = temp switch { <= 35.0 => 3, <= 36.0 => 1, <= 38.0 => 0, <= 39.0 => 1, _ => 2 },
        };

        int total = c.Values.Sum();
        var risk = total >= 7 ? News2Risk.High
                 : total >= 5 ? News2Risk.Medium
                 : c.Values.Any(x => x == 3) ? News2Risk.LowMedium
                 : News2Risk.Low;
        return new News2Result(total, c, risk);
    }
}
