using Kern.Cli;
using Spectre.Console;

return await KernCliApp.RunAsync(args, AnsiConsole.Console, TimeProvider.System);
