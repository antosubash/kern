using Microsoft.AspNetCore.Builder;
using Spectre.Console;

namespace Kern.Core;

public sealed record KernCommandContext(
    WebApplication App,
    IReadOnlyList<string> Arguments,
    IAnsiConsole Console,
    IReadOnlyList<IKernCommand> Commands,
    TimeProvider TimeProvider,
    KernOptions Options);
