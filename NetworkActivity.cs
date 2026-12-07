namespace WindControl;

internal sealed class NetworkActivity
{
    public long Sequence { get; set; }
    public string From { get; set; }
    public string To { get; set; }
    public string Type { get; set; }
    public string Lane { get; set; }
    public long Size { get; set; }
    public string Phase { get; set; }
    public string Batch { get; set; }
    public int BatchCount { get; set; }
    public bool File { get; set; }
    public long At { get; set; }
}

internal sealed class RelayPulse
{
    public long At { get; set; }
    public double Traffic { get; set; }
    public int LargeFiles { get; set; }
    public int Screens { get; set; }
    public HostLoad Host { get; set; }
}
