using Switch.Core.Conversion;

namespace Switch.Core.Orb;

public enum OrbStage
{
    Resting,
    Choosing,
    Converting,
}

public sealed record DropRequest(IReadOnlyList<string> Files, OutputFormat Format);

/// <summary>What the orb is doing. Holds no UI types, so every path through a drag can be tested.</summary>
public sealed class OrbSession(Engines? engines = null)
{
    private IReadOnlyList<string> _files = [];

    public OrbStage Stage { get; private set; } = OrbStage.Resting;

    public IReadOnlyList<OutputFormat> Formats { get; private set; } = [];

    /// <summary>Slice under the pointer, or -1.</summary>
    public int Hovered { get; private set; } = -1;

    public OutputFormat? HoveredFormat => Hovered >= 0 ? Formats[Hovered] : null;

    /// <summary>Files arrived over the orb. Opens the ring and returns true if any can be converted.</summary>
    public bool DragEnter(IReadOnlyList<string> files)
    {
        if (Stage != OrbStage.Resting) return Stage == OrbStage.Choosing;
        var formats = OutputFormat.For(files, engines);
        if (formats.Count == 0) return false;
        _files = files;
        Formats = formats;
        Hovered = -1;
        Stage = OrbStage.Choosing;
        return true;
    }

    /// <summary>The pointer moved, in ring units. Returns true if dropping here would convert.</summary>
    public bool DragOver(double x, double y)
    {
        if (Stage != OrbStage.Choosing) return false;
        Hovered = RingGeometry.HitTest(x, y, Formats.Count);
        return Hovered >= 0;
    }

    public void DragLeave()
    {
        if (Stage == OrbStage.Choosing) Rest();
    }

    /// <summary>The files were dropped. Returns what to convert, or null if they were not on a slice.</summary>
    public DropRequest? Drop()
    {
        if (Stage != OrbStage.Choosing) return null;
        if (HoveredFormat is not { } format)
        {
            Rest();
            return null;
        }

        var request = new DropRequest(_files, format);
        Rest();
        Stage = OrbStage.Converting;
        return request;
    }

    public void Finished()
    {
        if (Stage == OrbStage.Converting) Rest();
    }

    private void Rest()
    {
        Stage = OrbStage.Resting;
        Hovered = -1;
        Formats = [];
        _files = [];
    }
}
