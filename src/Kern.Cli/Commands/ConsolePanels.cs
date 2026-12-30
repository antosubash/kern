using Spectre.Console;

namespace Kern.Cli.Commands;

internal static class ConsolePanels
{
    public static void WriteError(IAnsiConsole console, string title, IReadOnlyList<string> messages)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(messages);

        string body = string.Join(
            Environment.NewLine,
            messages.Select(static message => $"[red]•[/] {Markup.Escape(message)}"));

        Panel panel = new(new Markup(body))
        {
            Header = new PanelHeader($"[bold red] {Markup.Escape(title)} [/]"),
            Border = BoxBorder.Rounded,
            BorderStyle = new Style(Color.Red),
            Padding = new Padding(1, 0, 1, 0),
        };

        console.Write(panel);
    }

    public static void WriteError(IAnsiConsole console, string title, string message) =>
        WriteError(console, title, [message]);
}
