using System.Globalization;
using Kern.Core;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Kern.Storage.Commands;

public sealed class StorageInfoCommand : IKernCommand
{
    public string Name => "storage:info";

    public string Description => "Display active object storage driver and redacted configuration";

    public Task<int> ExecuteAsync(KernCommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        cancellationToken.ThrowIfCancellationRequested();

        if (context.Arguments.Count > 0)
        {
            context.Console.MarkupLine(
                $"[red]{Markup.Escape($"Unknown option or argument '{context.Arguments[0]}'. Usage: storage:info.")}[/]");
            return Task.FromResult(1);
        }

        IKernStorage? storage = context.App.Services.GetService<IKernStorage>();
        if (storage is null)
        {
            Panel warning = new Panel("[yellow]Kern.Storage is not registered in this application.[/]")
                .Border(BoxBorder.Rounded)
                .BorderColor(Color.Yellow)
                .Header("storage:info");

            context.Console.Write(warning);
            return Task.FromResult(1);
        }

        KernStorageOptions? options = context.App.Services.GetService<KernStorageOptions>();

        Table table = new Table()
            .Border(TableBorder.Rounded)
            .AddColumn("Setting")
            .AddColumn("Value");

        table.AddRow("Driver", Markup.Escape(storage.DriverName));

        if (options is not null)
        {
            table.AddRow("Key Prefix", Markup.Escape(string.IsNullOrEmpty(options.KeyPrefix) ? "(none)" : options.KeyPrefix));
            table.AddRow("Max Upload Bytes", Markup.Escape(options.MaxUploadBytes.ToString(CultureInfo.InvariantCulture)));
            table.AddRow("Allowed Content Types", Markup.Escape(options.AllowedContentTypes.Count.ToString(CultureInfo.InvariantCulture)));
            table.AddRow("Default Signed URL Lifetime", Markup.Escape(options.DefaultSignedUrlLifetime.ToString("c", CultureInfo.InvariantCulture)));
            table.AddRow("Max Signed URL Lifetime", Markup.Escape(options.MaxSignedUrlLifetime.ToString("c", CultureInfo.InvariantCulture)));

            KernStorageDriver driver = options.ResolveDriver();
            if (driver == KernStorageDriver.S3 && options.S3 is not null)
            {
                bool hasExplicitCreds = !string.IsNullOrWhiteSpace(options.S3.AccessKeyId);
                table.AddRow("S3 Bucket", Markup.Escape(options.S3.Bucket));
                table.AddRow("S3 Region", Markup.Escape(options.S3.Region));
                table.AddRow("S3 Service URL", Markup.Escape(KernStorageValidator.FormatRedactedUri(options.S3.ServiceUrl)));
                table.AddRow("S3 Path Style", Markup.Escape(options.S3.ForcePathStyle ? "true" : "false"));
                table.AddRow("S3 Credentials", hasExplicitCreds ? "explicit (redacted)" : "default-chain");
            }
            else if (driver == KernStorageDriver.Local && !string.IsNullOrWhiteSpace(options.LocalRootPath))
            {
                table.AddRow("Local Root Path", Markup.Escape(Path.GetFullPath(options.LocalRootPath)));
            }
        }

        context.Console.Write(table);
        return Task.FromResult(0);
    }
}
