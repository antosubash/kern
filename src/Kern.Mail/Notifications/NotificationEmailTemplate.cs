using Kern.Core.Notifications;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace Kern.Mail.Notifications;

/// <summary>
/// Pure C# Blazor SSR email template used by <see cref="MailNotificationChannel"/>
/// so <c>Kern.Mail</c> stays on <c>Microsoft.NET.Sdk</c> with HTML + plain-text rendering via <c>HtmlRenderer</c>.
/// </summary>
public sealed class NotificationEmailTemplate : ComponentBase
{
    [Parameter]
    public string Title { get; set; } = string.Empty;

    [Parameter]
    public string Body { get; set; } = string.Empty;

    [Parameter]
    public string? Href { get; set; }

    [Parameter]
    public string? RecipientName { get; set; }

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.OpenElement(0, "div");
        builder.AddAttribute(1, "style", "font-family:system-ui,-apple-system,sans-serif;line-height:1.5;color:#0f172a;max-width:600px;margin:0 auto;padding:24px;");

        if (!string.IsNullOrWhiteSpace(RecipientName))
        {
            builder.OpenElement(2, "p");
            builder.AddAttribute(3, "style", "margin:0 0 12px;color:#475569;");
            builder.AddContent(4, $"Hi {RecipientName},");
            builder.CloseElement();
        }

        builder.OpenElement(5, "h1");
        builder.AddAttribute(6, "style", "margin:0 0 12px;font-size:20px;line-height:1.3;color:#0f172a;");
        builder.AddContent(7, Title);
        builder.CloseElement();

        builder.OpenElement(8, "p");
        builder.AddAttribute(9, "style", "margin:0 0 20px;font-size:15px;color:#334155;");
        builder.AddContent(10, Body);
        builder.CloseElement();

        if (!string.IsNullOrWhiteSpace(Href) && KernNotificationValidation.IsValidSafeHref(Href, 512))
        {
            builder.OpenElement(11, "p");
            builder.AddAttribute(12, "style", "margin:0;");
            builder.OpenElement(13, "a");
            builder.AddAttribute(14, "href", Href);
            builder.AddAttribute(15, "style", "display:inline-block;padding:10px 18px;border-radius:6px;background:#1d4ed8;color:#ffffff;text-decoration:none;font-weight:600;");
            builder.AddContent(16, "View details");
            builder.CloseElement();
            builder.CloseElement();
        }

        builder.CloseElement();
    }
}
