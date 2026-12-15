namespace Shubbak.Core.Rendering;

/// <summary>Which way a gradient runs across the shape it fills.</summary>
public enum GradientDirection
{
    /// <summary>Left to right: the first colour at the left edge.</summary>
    Horizontal,

    /// <summary>Top to bottom: the first colour along the top edge.</summary>
    Vertical,
}

/// <summary>
/// Two or more colours spread evenly across a shape, left to right or top to bottom.
/// </summary>
/// <remarks>
/// <para>
/// Written wherever a background goes, as the colours with an optional direction in
/// front: <c>#1e1e2e #11111b</c>, <c>vertical #11111b #11111b #14363c</c>,
/// <c>horizontal accent 60% #11111bd9</c>. Each colour is a colour exactly as
/// <see cref="Colour.TryParse"/> reads one, opacity included, so the one rule a
/// config already knows covers the gradient too. Left to right unless said, because
/// that is the way a bar is read.
/// </para>
/// <para>
/// Evenly spaced, with no positions of their own: a stop's position would be written
/// as a percentage, and a percentage after a colour already means its opacity. A
/// colour repeated holds its place instead - three of the bar's base colour and a
/// teal after them is a bar that only starts to glow in its last third.
/// </para>
/// <para>
/// Blended premultiplied, as CSS does, so a stop that fades to transparent fades the
/// colour beside it rather than darkening it on the way: <c>#8dbcff #8dbcff00</c> is a
/// blue that thins out, not a blue that turns grey and then thins out.
/// </para>
/// </remarks>
public sealed record Gradient
{
    public Gradient(IReadOnlyList<Colour> stops, GradientDirection direction = GradientDirection.Horizontal)
    {
        ArgumentNullException.ThrowIfNull(stops);

        if (stops.Count < 2) throw new ArgumentException("A gradient needs at least two colours.", nameof(stops));

        Stops = [.. stops];
        Direction = direction;
    }

    /// <summary>The colours, first to last, evenly spaced.</summary>
    public IReadOnlyList<Colour> Stops { get; }

    public GradientDirection Direction { get; }

    /// <summary>
    /// The one colour that stands in for the gradient wherever only one can be drawn:
    /// the stops averaged, weighted by how opaque each is.
    /// </summary>
    public Colour Average
    {
        get
        {
            double r = 0, g = 0, b = 0, a = 0;

            foreach (Colour stop in Stops)
            {
                r += stop.R * stop.A;
                g += stop.G * stop.A;
                b += stop.B * stop.A;
                a += stop.A;
            }

            if (a <= 0) return Colour.Transparent;

            return new Colour(
                (byte)Math.Round(r / a),
                (byte)Math.Round(g / a),
                (byte)Math.Round(b / a),
                (byte)Math.Round(a / Stops.Count));
        }
    }

    /// <summary>The colour a fraction <paramref name="t"/> of the way along, 0 to 1.</summary>
    public Colour At(double t)
    {
        double position = Math.Clamp(t, 0, 1) * (Stops.Count - 1);
        int index = Math.Min((int)position, Stops.Count - 2);

        return Mix(Stops[index], Stops[index + 1], position - index);
    }

    /// <summary>Every stop blended towards one colour, as a hover lightens a pill.</summary>
    public Gradient Lerp(Colour other, double t)
    {
        var stops = new Colour[Stops.Count];
        for (int i = 0; i < stops.Length; i++) stops[i] = Stops[i].Lerp(other, t);

        return new Gradient(stops, Direction);
    }

    /// <summary>Two colours mixed premultiplied, so a transparent stop does not drag the other towards black.</summary>
    private static Colour Mix(Colour from, Colour to, double t)
    {
        double alpha = from.A + ((to.A - from.A) * t);
        if (alpha <= 0) return Colour.Transparent;

        byte Channel(byte a, byte b) =>
            (byte)Math.Clamp(Math.Round(((a * from.A * (1 - t)) + (b * to.A * t)) / alpha), 0, 255);

        return new Colour(Channel(from.R, to.R), Channel(from.G, to.G), Channel(from.B, to.B), (byte)Math.Round(alpha));
    }

    /// <summary>
    /// Parses two or more colours, optionally after <c>horizontal</c> or <c>vertical</c>.
    /// </summary>
    /// <remarks>
    /// A word ending in <c>%</c> is the opacity of the colour before it, as in a single
    /// colour. One colour is not a gradient and is refused, so a caller that tries a
    /// colour first and a gradient second reads each value one way only.
    /// </remarks>
    public static bool TryParse(string? text, out Gradient? gradient)
    {
        gradient = null;

        if (string.IsNullOrWhiteSpace(text)) return false;

        string[] words = text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var direction = GradientDirection.Horizontal;
        int start = 0;

        if (words[0].Equals("horizontal", StringComparison.OrdinalIgnoreCase))
        {
            start = 1;
        }
        else if (words[0].Equals("vertical", StringComparison.OrdinalIgnoreCase))
        {
            direction = GradientDirection.Vertical;
            start = 1;
        }

        List<Colour> stops = [];

        for (int i = start; i < words.Length; i++)
        {
            string written = words[i];
            if (i + 1 < words.Length && words[i + 1].EndsWith('%')) written += " " + words[++i];

            if (!Colour.TryParse(written, out Colour colour)) return false;

            stops.Add(colour);
        }

        if (stops.Count < 2) return false;

        gradient = new Gradient(stops, direction);
        return true;
    }

    public bool Equals(Gradient? other) =>
        other is not null && Direction == other.Direction && Stops.SequenceEqual(other.Stops);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Direction);
        foreach (Colour stop in Stops) hash.Add(stop);

        return hash.ToHashCode();
    }

    public override string ToString() =>
        $"{Direction.ToString().ToLowerInvariant()} {string.Join(' ', Stops)}";
}
