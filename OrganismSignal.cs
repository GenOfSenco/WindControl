namespace WindControl;

internal sealed class OrganismSignal
{
    public string kind { get; set; }
    public string peer { get; set; }
    public string target { get; set; }
    public string lane { get; set; }
    public string data { get; set; }
    public string phase { get; set; }
    public string batch { get; set; }
    public int batchCount { get; set; }
    public bool file { get; set; }
    public long at { get; set; }
    public long size { get; set; }
    public int milliseconds { get; set; }
    public string title { get; set; }
    public string preview { get; set; }
    public string messageId { get; set; }
}
