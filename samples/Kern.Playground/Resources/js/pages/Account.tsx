import { Head, Link, router, usePage } from "@inertiajs/react";
import { HubConnectionBuilder, HubConnectionState } from "@microsoft/signalr";
import { useEffect, useState } from "react";
import {
  AccountSecurityPanel,
  type AccountSecuritySummary,
} from "../components/AccountSecurityPanel";

interface AuthUser {
  readonly id: string;
  readonly email: string;
  readonly name: string;
}
interface SharedAuthProps {
  readonly user: AuthUser | null;
  readonly can: { readonly manageAccount: boolean };
}
interface SessionSummary {
  readonly sessionId: string;
  readonly createdAt: string;
  readonly lastSeenAt: string;
  readonly expiresAt: string;
  readonly isCurrent: boolean;
}
interface AccountPageProps {
  readonly appName: string;
  readonly user: AuthUser;
  readonly currentSessionId: string;
  readonly privateChannel: string;
  readonly realtimeHubPath: string;
  readonly sessions: readonly SessionSummary[];
  readonly security: AccountSecuritySummary;
  readonly auth?: SharedAuthProps;
  [key: string]: unknown;
}

type RealtimeStatus = "connecting" | "connected" | "reconnecting" | "disconnected";
type PendingAction = "logout" | "revoke-all" | null;

const FOCUS_RING =
  "focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-blue-700 dark:focus-visible:outline-blue-400";
const NAV_LINK = `inline-flex min-h-9 items-center rounded-md px-3 py-1.5 text-sm font-medium text-slate-800 hover:bg-slate-100 dark:text-slate-200 dark:hover:bg-slate-800 ${FOCUS_RING}`;
const NAV_ACTIVE = `inline-flex min-h-9 items-center rounded-md bg-slate-100 px-3 py-1.5 text-sm font-bold text-blue-700 dark:bg-slate-800 dark:text-blue-300 ${FOCUS_RING}`;
const CARD =
  "rounded-xl border border-slate-300 bg-white p-5 dark:border-slate-700 dark:bg-slate-900 md:p-7";
const ALERT_RED =
  "mt-4 rounded-lg border border-red-300 bg-red-50 px-3 py-2.5 text-sm font-medium text-red-900 [overflow-wrap:anywhere] dark:border-red-700 dark:bg-red-950 dark:text-red-200";
const META_BOX =
  "rounded-lg border border-slate-200 bg-slate-50 p-3 dark:border-slate-700 dark:bg-slate-950";
const META_DT = "text-xs font-semibold uppercase tracking-wide text-slate-600 dark:text-slate-400";

const STATUS_BADGE: Record<
  RealtimeStatus,
  { readonly label: string; readonly dotClass: string; readonly containerClass: string }
> = {
  connecting: {
    label: "Connecting…",
    dotClass: "bg-slate-500 dark:bg-slate-400",
    containerClass:
      "border-slate-300 bg-slate-100 text-slate-800 dark:border-slate-700 dark:bg-slate-800 dark:text-slate-200",
  },
  connected: {
    label: "Connected",
    dotClass: "bg-emerald-600 dark:bg-emerald-400",
    containerClass:
      "border-emerald-300 bg-emerald-50 text-emerald-900 dark:border-emerald-700 dark:bg-emerald-950 dark:text-emerald-200",
  },
  reconnecting: {
    label: "Reconnecting…",
    dotClass: "bg-amber-600 dark:bg-amber-400",
    containerClass:
      "border-amber-300 bg-amber-50 text-amber-900 dark:border-amber-700 dark:bg-amber-950 dark:text-amber-200",
  },
  disconnected: {
    label: "Disconnected (session ended)",
    dotClass: "bg-red-600 dark:bg-red-400",
    containerClass:
      "border-red-300 bg-red-50 text-red-900 dark:border-red-700 dark:bg-red-950 dark:text-red-200",
  },
};

function formatUtcTimestamp(iso: string): string {
  const parsed = new Date(iso);
  return Number.isNaN(parsed.getTime())
    ? iso
    : `${parsed.toISOString().slice(0, 16).replace("T", " ")} UTC`;
}

function truncateSessionId(sessionId: string): string {
  return sessionId.length <= 16 ? sessionId : `${sessionId.slice(0, 8)}…${sessionId.slice(-4)}`;
}

async function readErrorMessage(response: Response, fallback: string): Promise<string> {
  let payload: unknown = null;
  try {
    payload = await response.json();
  } catch {
    return fallback;
  }
  if (typeof payload !== "object" || payload === null || Array.isArray(payload)) {
    return fallback;
  }
  for (const [key, value] of Object.entries(payload)) {
    if (
      (key === "detail" || key === "error" || key === "message" || key === "title") &&
      typeof value === "string" &&
      value.trim().length > 0
    ) {
      return value.trim();
    }
  }
  return fallback;
}

export default function Account() {
  const { props } = usePage<AccountPageProps>();
  const { appName, user, currentSessionId, privateChannel, realtimeHubPath, sessions } = props;

  const [realtimeStatus, setRealtimeStatus] = useState<RealtimeStatus>("connecting");
  const [disconnectNotice, setDisconnectNotice] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [statusMessage, setStatusMessage] = useState<string | null>(null);
  const [pendingAction, setPendingAction] = useState<PendingAction>(null);
  const [revokingSessionId, setRevokingSessionId] = useState<string | null>(null);

  useEffect(() => {
    if (!realtimeHubPath || !privateChannel) {
      setRealtimeStatus("disconnected");
      return;
    }

    let disposed = false;
    const connection = new HubConnectionBuilder()
      .withUrl(realtimeHubPath)
      .withAutomaticReconnect()
      .build();

    const fail = (message: string) => {
      if (!disposed) {
        setRealtimeStatus("disconnected");
        setDisconnectNotice(message);
      }
    };
    const subscribe = () => {
      if (!disposed && connection.state === HubConnectionState.Connected) {
        void connection
          .invoke("Subscribe", privateChannel)
          .catch(() =>
            fail(
              "Unable to subscribe to your private realtime channel. Your session may have ended.",
            ),
          );
      }
    };

    connection.onreconnecting(() => {
      if (!disposed) setRealtimeStatus("reconnecting");
    });
    connection.onreconnected(() => {
      if (!disposed) {
        setRealtimeStatus("connected");
        setDisconnectNotice(null);
        subscribe();
      }
    });
    connection.onclose(() =>
      fail(
        "Your realtime connection was closed — this session has ended or was revoked. Sign in again to continue.",
      ),
    );

    setRealtimeStatus("connecting");
    setDisconnectNotice(null);
    void connection.start().then(
      () => {
        if (!disposed) {
          setRealtimeStatus("connected");
          subscribe();
        }
      },
      () =>
        fail("Unable to establish a realtime connection. Your session may have expired or ended."),
    );

    return () => {
      disposed = true;
      const stop = () => void connection.stop().catch(() => undefined);
      if (connection.state === HubConnectionState.Connected) {
        void connection
          .invoke("Unsubscribe", privateChannel)
          .catch(() => undefined)
          .finally(stop);
      } else {
        stop();
      }
    };
  }, [privateChannel, realtimeHubPath]);

  const busy = pendingAction !== null || revokingSessionId !== null;
  const badge = STATUS_BADGE[realtimeStatus];

  async function runSignOutAction(action: "logout" | "revoke-all", url: string, label: string) {
    if (busy) return;
    setPendingAction(action);
    setError(null);
    setStatusMessage(null);
    try {
      const response = await fetch(url, {
        method: "POST",
        headers: { Accept: "application/json" },
      });
      if (response.ok || response.status === 401) {
        window.location.assign("/login");
        return;
      }
      setError(
        await readErrorMessage(
          response,
          `${label} failed (HTTP ${response.status}). Please try again.`,
        ),
      );
    } catch {
      setError(`Network error during ${label.toLowerCase()}. Please try again.`);
    } finally {
      setPendingAction(null);
    }
  }

  async function handleRevokeSession(session: SessionSummary) {
    if (busy) return;
    setRevokingSessionId(session.sessionId);
    setError(null);
    setStatusMessage(null);
    try {
      const response = await fetch(`/api/auth/sessions/${encodeURIComponent(session.sessionId)}`, {
        method: "DELETE",
        headers: { Accept: "application/json" },
      });
      if (response.status === 401) {
        window.location.assign("/login");
        return;
      }
      if (!response.ok) {
        setError(
          await readErrorMessage(
            response,
            `Failed to revoke session (HTTP ${response.status}). Please try again.`,
          ),
        );
        return;
      }
      if (session.isCurrent || session.sessionId === currentSessionId) {
        window.location.assign("/login");
        return;
      }
      setStatusMessage("Session revoked.");
      router.reload({ only: ["sessions"] });
    } catch {
      setError("Network error while revoking session. Please try again.");
    } finally {
      setRevokingSessionId(null);
    }
  }

  return (
    <>
      <Head title={`${appName} — Account`} />
      <div className="min-h-screen flex flex-col bg-slate-50 text-slate-900 dark:bg-slate-950 dark:text-slate-100">
        <a
          href="#main-content"
          className="sr-only focus:not-sr-only focus:fixed focus:top-2 focus:left-2 focus:z-50 focus:rounded-md focus:bg-blue-700 focus:px-4 focus:py-2 focus:font-semibold focus:text-white dark:focus:bg-blue-400 dark:focus:text-slate-950"
        >
          Skip to main content
        </a>

        <header className="border-b border-slate-300 bg-white dark:border-slate-700 dark:bg-slate-900">
          <div className="mx-auto flex w-full max-w-6xl flex-wrap items-center justify-between gap-3 px-4 py-3 md:px-6">
            <div className="flex items-center gap-2.5 font-bold text-base">
              <span
                aria-hidden="true"
                className="inline-grid h-8 w-8 place-items-center rounded-lg bg-blue-700 font-extrabold text-white dark:bg-blue-400 dark:text-slate-950"
              >
                K
              </span>
              <span>{appName}</span>
            </div>
            <nav aria-label="Primary navigation" className="flex flex-wrap items-center gap-2">
              <Link href="/" className={NAV_LINK}>
                Home
              </Link>
              <Link href="/tasks" className={NAV_LINK}>
                Tasks
              </Link>
              <Link href="/assistant" className={NAV_LINK}>
                Assistant
              </Link>
              <a href="/ssr" className={NAV_LINK}>
                SSR
              </a>
              <Link href="/account" aria-current="page" className={NAV_ACTIVE}>
                Account
              </Link>
            </nav>
          </div>
        </header>

        <main
          id="main-content"
          className="mx-auto flex w-full max-w-6xl flex-1 flex-col gap-6 px-4 py-6 md:px-6 md:py-8"
        >
          <section aria-labelledby="account-heading" className={CARD}>
            <div className="flex flex-wrap items-start justify-between gap-4">
              <div className="min-w-0">
                <p className="text-xs font-bold uppercase tracking-wider text-blue-700 dark:text-blue-300">
                  Signed-in Account
                </p>
                <h1
                  id="account-heading"
                  className="mt-2 text-2xl font-bold leading-tight text-slate-900 [overflow-wrap:anywhere] dark:text-slate-100 md:text-3xl"
                >
                  {user.name}
                </h1>
                <p className="mt-1 text-sm text-slate-700 [overflow-wrap:anywhere] dark:text-slate-300">
                  {user.email}
                </p>
              </div>
              <span
                aria-live="polite"
                className={`inline-flex items-center gap-1.5 rounded-full border px-3 py-1 text-xs font-semibold ${badge.containerClass}`}
              >
                <span aria-hidden="true" className={`h-2 w-2 rounded-full ${badge.dotClass}`} />
                {badge.label}
              </span>
            </div>

            <dl className="mt-5 grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
              <div className={META_BOX}>
                <dt className={META_DT}>User ID</dt>
                <dd className="mt-1 font-mono text-xs font-semibold text-slate-900 [overflow-wrap:anywhere] dark:text-slate-100">
                  {user.id}
                </dd>
              </div>
              <div className={META_BOX}>
                <dt className={META_DT}>Current Session</dt>
                <dd
                  title={currentSessionId}
                  className="mt-1 font-mono text-xs font-semibold text-slate-900 [overflow-wrap:anywhere] dark:text-slate-100"
                >
                  {truncateSessionId(currentSessionId)}
                </dd>
              </div>
              <div className={`${META_BOX} sm:col-span-2 lg:col-span-1`}>
                <dt className={META_DT}>Private Realtime Channel</dt>
                <dd className="mt-1 font-mono text-xs font-semibold text-blue-800 [overflow-wrap:anywhere] dark:text-blue-300">
                  {privateChannel}
                </dd>
              </div>
            </dl>

            <div className="mt-5 flex flex-wrap gap-3">
              <button
                type="button"
                onClick={() => void runSignOutAction("logout", "/api/auth/logout", "Sign-out")}
                disabled={busy}
                className={`inline-flex min-h-10 items-center justify-center rounded-lg bg-blue-700 px-4 py-2 text-sm font-semibold text-white hover:bg-blue-800 disabled:cursor-not-allowed disabled:opacity-60 dark:bg-blue-400 dark:text-slate-950 dark:hover:bg-blue-300 ${FOCUS_RING}`}
              >
                {pendingAction === "logout" ? "Signing out…" : "Sign out"}
              </button>
              <button
                type="button"
                onClick={() =>
                  void runSignOutAction(
                    "revoke-all",
                    "/api/auth/sessions/revoke-all",
                    "Sign out all devices",
                  )
                }
                disabled={busy}
                className={`inline-flex min-h-10 items-center justify-center rounded-lg border border-red-300 bg-red-50 px-4 py-2 text-sm font-semibold text-red-900 hover:bg-red-100 disabled:cursor-not-allowed disabled:opacity-60 dark:border-red-700 dark:bg-red-950 dark:text-red-200 dark:hover:bg-red-900 ${FOCUS_RING}`}
              >
                {pendingAction === "revoke-all" ? "Signing out all…" : "Sign out all devices"}
              </button>
            </div>

            {disconnectNotice && (
              <div role="alert" className={ALERT_RED}>
                {disconnectNotice}
              </div>
            )}
            {error && (
              <div role="alert" className={ALERT_RED}>
                {error}
              </div>
            )}
            {statusMessage && (
              <div
                role="status"
                className="mt-4 rounded-lg border border-emerald-300 bg-emerald-50 px-3 py-2.5 text-sm font-medium text-emerald-900 dark:border-emerald-700 dark:bg-emerald-950 dark:text-emerald-200"
              >
                {statusMessage}
              </div>
            )}
          </section>

          <AccountSecurityPanel security={props.security} />

          <section aria-labelledby="sessions-heading" className={CARD}>
            <div className="flex flex-wrap items-baseline justify-between gap-2">
              <h2
                id="sessions-heading"
                className="text-xl font-bold text-slate-900 dark:text-slate-100"
              >
                Active sessions
              </h2>
              <span className="text-sm font-medium text-slate-600 dark:text-slate-400">
                {sessions.length} {sessions.length === 1 ? "session" : "sessions"}
              </span>
            </div>

            {sessions.length === 0 ? (
              <p className="mt-4 text-sm text-slate-700 dark:text-slate-300">
                No active sessions found.
              </p>
            ) : (
              <div className="mt-4 overflow-x-auto">
                <table className="w-full min-w-[40rem] border-collapse text-left text-sm">
                  <thead>
                    <tr className="border-b border-slate-300 text-xs font-semibold uppercase tracking-wide text-slate-600 dark:border-slate-700 dark:text-slate-400">
                      <th scope="col" className="py-2.5 pr-4">
                        Session ID
                      </th>
                      <th scope="col" className="py-2.5 pr-4">
                        Created
                      </th>
                      <th scope="col" className="py-2.5 pr-4">
                        Last Seen
                      </th>
                      <th scope="col" className="py-2.5 pr-4">
                        Expires
                      </th>
                      <th scope="col" className="py-2.5 text-right">
                        Action
                      </th>
                    </tr>
                  </thead>
                  <tbody className="divide-y divide-slate-200 dark:divide-slate-800">
                    {sessions.map((session) => {
                      const shortId = truncateSessionId(session.sessionId);
                      const isRevoking = revokingSessionId === session.sessionId;
                      return (
                        <tr key={session.sessionId}>
                          <td className="py-3 pr-4 align-middle">
                            <div className="flex flex-wrap items-center gap-2">
                              <code
                                title={session.sessionId}
                                className="rounded bg-slate-100 px-2 py-0.5 font-mono text-xs font-semibold text-blue-800 [overflow-wrap:anywhere] dark:bg-slate-800 dark:text-blue-300"
                              >
                                {shortId}
                              </code>
                              {session.isCurrent && (
                                <span className="inline-flex items-center rounded-full border border-emerald-300 bg-emerald-50 px-2.5 py-0.5 text-xs font-semibold text-emerald-900 dark:border-emerald-700 dark:bg-emerald-950 dark:text-emerald-200">
                                  Current
                                </span>
                              )}
                            </div>
                          </td>
                          <td className="py-3 pr-4 align-middle whitespace-nowrap text-slate-700 dark:text-slate-300">
                            <time dateTime={session.createdAt}>
                              {formatUtcTimestamp(session.createdAt)}
                            </time>
                          </td>
                          <td className="py-3 pr-4 align-middle whitespace-nowrap text-slate-700 dark:text-slate-300">
                            <time dateTime={session.lastSeenAt}>
                              {formatUtcTimestamp(session.lastSeenAt)}
                            </time>
                          </td>
                          <td className="py-3 pr-4 align-middle whitespace-nowrap text-slate-700 dark:text-slate-300">
                            <time dateTime={session.expiresAt}>
                              {formatUtcTimestamp(session.expiresAt)}
                            </time>
                          </td>
                          <td className="py-3 align-middle text-right">
                            <button
                              type="button"
                              onClick={() => void handleRevokeSession(session)}
                              disabled={busy}
                              aria-label={
                                session.isCurrent
                                  ? "Revoke current session"
                                  : `Revoke session ${shortId}`
                              }
                              className={`inline-flex min-h-9 items-center justify-center rounded-md border border-slate-300 bg-slate-100 px-3 py-1.5 text-xs font-semibold text-slate-900 hover:border-red-300 hover:bg-red-50 hover:text-red-900 disabled:cursor-not-allowed disabled:opacity-60 dark:border-slate-600 dark:bg-slate-800 dark:text-slate-100 dark:hover:border-red-700 dark:hover:bg-red-950 dark:hover:text-red-200 ${FOCUS_RING}`}
                            >
                              {isRevoking ? "Revoking…" : "Revoke"}
                            </button>
                          </td>
                        </tr>
                      );
                    })}
                  </tbody>
                </table>
              </div>
            )}
          </section>
        </main>

        <footer className="border-t border-slate-300 bg-white text-sm text-slate-700 dark:border-slate-700 dark:bg-slate-900 dark:text-slate-300">
          <div className="mx-auto flex w-full max-w-6xl flex-wrap items-center justify-between gap-3 px-4 py-4 md:px-6">
            <span>{appName} · Cross-node SignalR session revocation</span>
            <Link
              href="/"
              className={`font-medium text-blue-700 underline underline-offset-2 dark:text-blue-300 ${FOCUS_RING}`}
            >
              Back to home
            </Link>
          </div>
        </footer>
      </div>
    </>
  );
}
