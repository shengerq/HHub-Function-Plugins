namespace Hhub.WindowsSettings;

public sealed record GamingOption(string Value, string Label);
public sealed record GamingControl(string Id, string Group, string Title, string Kind, string? Value,
    bool Available = true, string? Notice = null, GamingOption[]? Options = null,
    double Minimum = 0, double Maximum = 100, double Step = 1, long Revision = 0,
    string? Confirmation = null, DateTimeOffset? ReadAtUtc = null);

public interface IGamingSettingsPlatform : IDisposable
{
    IReadOnlyList<GamingControl> Enumerate();
    GamingControl Read(string id);
    GamingControl Write(string id, string value);
    GamingControl Confirm(string id, bool keep);
}
