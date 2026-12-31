using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace Kern.Core.UI;

/// <summary>
/// Zero-JavaScript Blazor SSR banner component rendering one-time <see cref="KernFlashMessage"/> items
/// with accessible ARIA roles and Rule 16 <c>/vendor/kern-ui/kern-ui.css</c> alert classes.
/// </summary>
public sealed class KernFlashBanner : ComponentBase
{
    [Parameter]
    public IReadOnlyList<KernFlashMessage>? Messages { get; set; }

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (Messages is null || Messages.Count == 0)
        {
            return;
        }

        builder.OpenElement(0, "div");
        builder.AddAttribute(1, "class", "kern-flash-stack");

        foreach (KernFlashMessage message in Messages)
        {
            if (message is null || string.IsNullOrWhiteSpace(message.Text))
            {
                continue;
            }

            bool isAlert = string.Equals(message.Level, KernFlashLevel.Error, StringComparison.Ordinal) ||
                           string.Equals(message.Level, KernFlashLevel.Warning, StringComparison.Ordinal);

            string cssClass = message.Level switch
            {
                KernFlashLevel.Success => "kern-alert kern-alert-success",
                KernFlashLevel.Warning => "kern-alert kern-alert-warning",
                KernFlashLevel.Error => "kern-alert kern-alert-danger",
                _ => "kern-alert kern-alert-info",
            };

            builder.OpenElement(2, "div");
            builder.AddAttribute(3, "class", cssClass);
            builder.AddAttribute(4, "role", isAlert ? "alert" : "status");
            builder.AddAttribute(5, "aria-live", isAlert ? "assertive" : "polite");
            builder.AddContent(6, message.Text);
            builder.CloseElement();
        }

        builder.CloseElement();
    }
}
