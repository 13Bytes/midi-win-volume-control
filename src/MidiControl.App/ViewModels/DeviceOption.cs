namespace MidiControl.App.ViewModels;

/// <summary>An entry of the MIDI device ComboBoxes. Equality is by <see cref="Name"/> only (null = "None").</summary>
public sealed record DeviceOption(string? Name, string Display)
{
    public static DeviceOption None { get; } = new(null, "(None)");

    public bool Equals(DeviceOption? other) => other is not null && string.Equals(Name, other.Name, StringComparison.Ordinal);

    public override int GetHashCode() => Name is null ? 0 : StringComparer.Ordinal.GetHashCode(Name);

    public override string ToString() => Display;

    /// <summary>"(None)", then the present devices, plus the saved device marked "(disconnected)" if it is absent.</summary>
    public static IReadOnlyList<DeviceOption> Build(IReadOnlyList<string> present, string? selected)
    {
        var list = new List<DeviceOption> { None };
        list.AddRange(present.Distinct(StringComparer.Ordinal).Select(n => new DeviceOption(n, n)));
        if (!string.IsNullOrEmpty(selected) && !present.Contains(selected, StringComparer.Ordinal))
        {
            list.Add(new DeviceOption(selected, $"{selected} (disconnected)"));
        }

        return list;
    }
}
