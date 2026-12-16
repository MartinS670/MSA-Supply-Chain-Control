namespace Cargo3.Briar;

// Global Options are part of the external policy snapshot. Missing settings
// leave additional native requests disabled until a verified profile is loaded.
internal sealed class ProducerOrderSettings
{
    public bool IndustryInputs { get; set; }
    public int IndustryStartPercent { get; set; }
    public int IndustryTargetPercent { get; set; }
    public bool SignatureInputs { get; set; }
    public int SignatureStartPercent { get; set; }
    public int SignatureTargetPercent { get; set; }
    public int ExtractorThreshold { get; set; }
    public int ExtractorMinimum { get; set; }
    public bool IndustryLargeLoads { get; set; }
    public int IndustryShipmentTon { get; set; }
    public bool IndustryFullTruck { get; set; }
    public bool SignatureLargeLoads { get; set; }
    public int SignatureShipmentTon { get; set; }
    public bool SignatureFullTruck { get; set; }
    public int IndustryShipmentWaitMinutes { get; set; }
}

internal static partial class BriarRuntime
{
    internal static ProducerOrderSettings ProducerOrders => profile?.ProducerOrders;
}
