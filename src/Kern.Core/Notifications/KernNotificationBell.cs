using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;

namespace Kern.Core.Notifications;

/// <summary>
/// Zero-JavaScript Blazor SSR notification bell component built with semantic HTML, accessible labeling,
/// and Rule 16 <c>/vendor/kern-ui/kern-ui.css</c> design tokens.
/// </summary>
public sealed class KernNotificationBell : ComponentBase
{
    [Parameter]
    public long UnreadCount { get; set; }

    [Parameter]
    public string Href { get; set; } = "/notifications";

    [Parameter]
    public string AriaLabel { get; set; } = "Notifications";

    [Parameter]
    public int MaxBadgeCount { get; set; } = 99;

    [Parameter]
    public bool Active { get; set; }

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        long safeCount = Math.Max(0, UnreadCount);
        int safeMax = Math.Max(1, MaxBadgeCount);
        string baseLabel = string.IsNullOrWhiteSpace(AriaLabel) ? "Notifications" : AriaLabel.Trim();
        string fullAriaLabel = safeCount > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{baseLabel}, {safeCount} unread")
            : string.Create(CultureInfo.InvariantCulture, $"{baseLabel}, no unread notifications");
        string safeHref = KernNotificationValidation.IsValidSafeHref(Href, 512) && !string.IsNullOrWhiteSpace(Href)
            ? Href
            : "/notifications";

        builder.OpenElement(0, "a");
        builder.AddAttribute(1, "class", "kern-notification-bell");
        builder.AddAttribute(2, "href", safeHref);
        builder.AddAttribute(3, "aria-label", fullAriaLabel);
        if (Active)
        {
            builder.AddAttribute(4, "aria-current", "page");
        }

        builder.OpenElement(5, "svg");
        builder.AddAttribute(6, "class", "kern-notification-bell-icon");
        builder.AddAttribute(7, "viewBox", "0 0 24 24");
        builder.AddAttribute(8, "width", "20");
        builder.AddAttribute(9, "height", "20");
        builder.AddAttribute(10, "fill", "none");
        builder.AddAttribute(11, "stroke", "currentColor");
        builder.AddAttribute(12, "stroke-width", "2");
        builder.AddAttribute(13, "stroke-linecap", "round");
        builder.AddAttribute(14, "stroke-linejoin", "round");
        builder.AddAttribute(15, "aria-hidden", "true");
        builder.AddAttribute(16, "focusable", "false");

        builder.OpenElement(17, "path");
        builder.AddAttribute(18, "d", "M6 8a6 6 0 0 1 12 0c0 7 3 9 3 9H3s3-2 3-9");
        builder.CloseElement();

        builder.OpenElement(19, "path");
        builder.AddAttribute(20, "d", "M10.3 21a1.94 1.94 0 0 0 3.4 0");
        builder.CloseElement();

        builder.CloseElement();

        if (safeCount > 0)
        {
            string badgeText = safeCount > safeMax
                ? string.Create(CultureInfo.InvariantCulture, $"{safeMax}+")
                : safeCount.ToString(CultureInfo.InvariantCulture);

            builder.OpenElement(21, "span");
            builder.AddAttribute(22, "class", "kern-notification-bell-badge");
            builder.AddAttribute(23, "aria-hidden", "true");
            builder.AddContent(24, badgeText);
            builder.CloseElement();
        }

        builder.CloseElement();
    }
}
