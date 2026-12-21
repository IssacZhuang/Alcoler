namespace Alcoler.Cli.Rendering;

public sealed class AnsiStyle(bool enabled)
{
    public bool Enabled { get; } = enabled;

    public static AnsiStyle Detect(bool noColorFlag, bool isRedirected)
    {
        if (noColorFlag || isRedirected)
            return new AnsiStyle(false);
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR")))
            return new AnsiStyle(false);
        if (string.Equals(Environment.GetEnvironmentVariable("TERM"), "dumb", StringComparison.OrdinalIgnoreCase))
            return new AnsiStyle(false);
        return new AnsiStyle(true);
    }

    public string Bold(string text) => Wrap("1", text);

    public string Dim(string text) => Wrap("2", text);

    public string Red(string text) => Wrap("31", text);

    public string Green(string text) => Wrap("32", text);

    public string Yellow(string text) => Wrap("33", text);

    public string Blue(string text) => Wrap("34", text);

    public string Cyan(string text) => Wrap("36", text);

    private string Wrap(string code, string text) =>
        Enabled && text.Length > 0 ? $"\x1b[{code}m{text}\x1b[0m" : text;
}
