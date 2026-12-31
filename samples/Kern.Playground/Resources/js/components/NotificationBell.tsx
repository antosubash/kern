import { usePage } from "@inertiajs/react";

function readUnreadCount(props: object): number {
  for (const [key, value] of Object.entries(props)) {
    if (key === "unreadNotifications" && typeof value === "number" && Number.isFinite(value)) {
      return Math.max(0, Math.floor(value));
    }
  }
  return 0;
}

export function NotificationBell() {
  const { props } = usePage();
  const unreadCount = readUnreadCount(props);
  const badgeText = unreadCount > 99 ? "99+" : String(unreadCount);
  const ariaLabel =
    unreadCount > 0
      ? `Notifications, ${unreadCount} unread`
      : "Notifications, no unread notifications";

  return (
    <a
      href="/notifications"
      aria-label={ariaLabel}
      className="relative inline-flex shrink-0 items-center justify-center border border-[var(--kern-border)] bg-[var(--kern-surface)] p-2 text-[var(--kern-text)] hover:border-[var(--kern-accent)] hover:bg-[var(--kern-surface-subtle)]"
      style={{
        minWidth: "var(--kern-touch-target)",
        minHeight: "var(--kern-touch-target)",
        borderRadius: "var(--kern-radius-sm)",
      }}
    >
      <svg
        viewBox="0 0 24 24"
        width="20"
        height="20"
        fill="none"
        stroke="currentColor"
        strokeWidth="2"
        strokeLinecap="round"
        strokeLinejoin="round"
        aria-hidden="true"
        focusable="false"
        className="block h-5 w-5"
      >
        <path d="M6 8a6 6 0 0 1 12 0c0 7 3 9 3 9H3s3-2 3-9" />
        <path d="M10.3 21a1.94 1.94 0 0 0 3.4 0" />
      </svg>
      {unreadCount > 0 ? (
        <span
          aria-hidden="true"
          className="absolute -top-1.5 -right-1.5 inline-flex h-5 min-w-5 items-center justify-center rounded-full bg-[var(--kern-accent)] px-1.5 text-xs font-bold leading-none tabular-nums text-[var(--kern-accent-contrast)]"
        >
          {badgeText}
        </span>
      ) : null}
    </a>
  );
}
