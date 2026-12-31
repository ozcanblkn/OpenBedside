namespace OpenBedside.Protocol;

public enum VitalParameter : ushort
{
    HeartRate = 1,
    SpO2 = 2,
    RespRate = 3,
    NibpSystolic = 4,
    NibpDiastolic = 5,
    NibpMean = 6,
    Temperature = 7,
    /// <summary>1 = on supplemental oxygen, 0 = room air (NEWS2 input).</summary>
    SupplementalO2 = 8,
    /// <summary>0 = Alert, 1 = new Confusion/Voice/Pain/Unresponsive (NEWS2 ACVPU).</summary>
    Consciousness = 9,
}

/// <summary>Mapping to ISO/IEEE 11073-10101 nomenclature (MDC) and UCUM — what HL7/FHIR consumers expect.</summary>
public sealed record ParameterInfo(VitalParameter Parameter, string Display, string? MdcCode, string? MdcRefId, string Ucum, string UnitDisplay, int Decimals);

public static class Parameters
{
    public static readonly IReadOnlyDictionary<VitalParameter, ParameterInfo> All = new Dictionary<VitalParameter, ParameterInfo>
    {
        [VitalParameter.HeartRate] = new(VitalParameter.HeartRate, "Heart rate", "147842", "MDC_ECG_HEART_RATE", "/min", "bpm", 0),
        [VitalParameter.SpO2] = new(VitalParameter.SpO2, "SpO2", "150456", "MDC_PULS_OXIM_SAT_O2", "%", "%", 0),
        [VitalParameter.RespRate] = new(VitalParameter.RespRate, "Respiratory rate", "151562", "MDC_RESP_RATE", "/min", "rpm", 0),
        [VitalParameter.NibpSystolic] = new(VitalParameter.NibpSystolic, "NIBP systolic", "150021", "MDC_PRESS_BLD_NONINV_SYS", "mm[Hg]", "mmHg", 0),
        [VitalParameter.NibpDiastolic] = new(VitalParameter.NibpDiastolic, "NIBP diastolic", "150022", "MDC_PRESS_BLD_NONINV_DIA", "mm[Hg]", "mmHg", 0),
        [VitalParameter.NibpMean] = new(VitalParameter.NibpMean, "NIBP mean", "150023", "MDC_PRESS_BLD_NONINV_MEAN", "mm[Hg]", "mmHg", 0),
        [VitalParameter.Temperature] = new(VitalParameter.Temperature, "Body temperature", "150364", "MDC_TEMP_BODY", "Cel", "°C", 1),
        [VitalParameter.SupplementalO2] = new(VitalParameter.SupplementalO2, "Supplemental oxygen", null, null, "{flag}", "", 0),
        [VitalParameter.Consciousness] = new(VitalParameter.Consciousness, "ACVPU", null, null, "{flag}", "", 0),
    };

    public static ParameterInfo Info(this VitalParameter p) =>
        All.TryGetValue(p, out var info) ? info : new ParameterInfo(p, p.ToString(), null, null, "1", "", 2);
}
