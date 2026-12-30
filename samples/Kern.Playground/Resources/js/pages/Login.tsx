import { Head, Link, usePage } from "@inertiajs/react";
import { type FormEvent, useState } from "react";

interface AuthUser {
  readonly id: string;
  readonly email: string;
  readonly name: string;
}

interface SharedAuthProps {
  readonly user: AuthUser | null;
  readonly can: {
    readonly manageAccount: boolean;
  };
}

interface LoginPageProps {
  readonly appName: string;
  readonly expired: boolean;
  readonly returnUrl: string | null;
  readonly demoEmail: string;
  readonly auth?: SharedAuthProps;
  [key: string]: unknown;
}

const FOCUS_RING =
  "focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-blue-700 dark:focus-visible:outline-blue-400";
const NAV_LINK = `inline-flex min-h-9 items-center rounded-md px-3 py-1.5 text-sm font-medium text-slate-800 hover:bg-slate-100 dark:text-slate-200 dark:hover:bg-slate-800 ${FOCUS_RING}`;
const NAV_ACTIVE = `inline-flex min-h-9 items-center rounded-md bg-slate-100 px-3 py-1.5 text-sm font-bold text-blue-700 dark:bg-slate-800 dark:text-blue-300 ${FOCUS_RING}`;

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function readProperty(obj: object, key: string): unknown {
  for (const [entryKey, value] of Object.entries(obj)) {
    if (entryKey === key) {
      return value;
    }
  }
  return undefined;
}

function firstString(value: unknown): string | null {
  if (typeof value === "string" && value.trim().length > 0) {
    return value.trim();
  }
  if (Array.isArray(value)) {
    const first = value.find(
      (entry): entry is string => typeof entry === "string" && entry.trim().length > 0,
    );
    return first ? first.trim() : null;
  }
  return null;
}

function parseLoginError(payload: unknown, status: number): string {
  if (isRecord(payload)) {
    const rawErrors = readProperty(payload, "errors");
    if (isRecord(rawErrors)) {
      const messages = Object.values(rawErrors)
        .map(firstString)
        .filter((msg): msg is string => msg !== null);
      if (messages.length > 0) {
        return messages.join(" ");
      }
    }

    const detail =
      firstString(readProperty(payload, "detail")) ??
      firstString(readProperty(payload, "error")) ??
      firstString(readProperty(payload, "message")) ??
      firstString(readProperty(payload, "title"));
    if (detail) {
      return detail;
    }
  }

  if (status === 401) {
    return "Invalid email or password.";
  }
  if (status === 400) {
    return "Please check your email and password and try again.";
  }
  return `Sign-in failed (HTTP ${status}). Please try again.`;
}

function hasControlCharacter(value: string): boolean {
  for (let index = 0; index < value.length; index += 1) {
    const code = value.charCodeAt(index);
    if (code < 0x20 || code === 0x7f) {
      return true;
    }
  }
  return false;
}

function resolveLocalReturnUrl(candidate: string | null): string {
  if (!candidate) {
    return "/account";
  }
  const trimmed = candidate.trim();
  if (
    trimmed.length === 0 ||
    !trimmed.startsWith("/") ||
    trimmed.startsWith("//") ||
    trimmed.includes("\\") ||
    hasControlCharacter(trimmed)
  ) {
    return "/account";
  }
  return trimmed;
}

export default function Login() {
  const { props } = usePage<LoginPageProps>();
  const { appName, expired, returnUrl, demoEmail, auth } = props;

  const [email, setEmail] = useState("");
  const [password, setPassword] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [submitting, setSubmitting] = useState(false);

  async function handleSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (submitting) {
      return;
    }

    setSubmitting(true);
    setError(null);

    const trimmedEmail = email.trim();
    const requestBody: { email: string; password: string; returnUrl?: string } = {
      email: trimmedEmail,
      password,
    };
    if (returnUrl) {
      requestBody.returnUrl = returnUrl;
    }

    try {
      const response = await fetch("/api/auth/login", {
        method: "POST",
        headers: {
          "Content-Type": "application/json",
          Accept: "application/json",
        },
        body: JSON.stringify(requestBody),
      });

      if (!response.ok) {
        let payload: unknown = null;
        try {
          payload = await response.json();
        } catch {
          payload = null;
        }
        setError(parseLoginError(payload, response.status));
        return;
      }

      // Full navigation ensures fresh server-rendered session cookies and shared auth props.
      window.location.assign(resolveLocalReturnUrl(returnUrl));
    } catch {
      setError("Network error while signing in. Please try again.");
    } finally {
      setSubmitting(false);
    }
  }

  return (
    <>
      <Head title={`${appName} — Sign in`} />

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
              <Link
                href={auth?.user ? "/account" : "/login"}
                aria-current="page"
                className={NAV_ACTIVE}
              >
                {auth?.user ? "Account" : "Sign in"}
              </Link>
            </nav>
          </div>
        </header>

        <main
          id="main-content"
          className="mx-auto flex w-full max-w-md flex-1 flex-col justify-center px-4 py-8 md:px-6"
        >
          <section
            aria-labelledby="login-heading"
            className="rounded-xl border border-slate-300 bg-white p-6 dark:border-slate-700 dark:bg-slate-900 md:p-7"
          >
            <p className="text-xs font-bold uppercase tracking-wider text-blue-700 dark:text-blue-300">
              Kern.Auth · Cookie Sessions
            </p>
            <h1
              id="login-heading"
              className="mt-2 text-2xl font-bold leading-tight text-slate-900 dark:text-slate-100"
            >
              Sign in
            </h1>
            <p className="mt-2 text-sm leading-relaxed text-slate-700 dark:text-slate-300">
              Sign in to manage your active sessions and view your private realtime channel.
            </p>

            {expired && (
              <div
                role="status"
                className="mt-4 rounded-lg border border-amber-300 bg-amber-50 px-3 py-2.5 text-sm font-medium text-amber-900 dark:border-amber-700 dark:bg-amber-950 dark:text-amber-200"
              >
                Your session expired. Sign in again to continue.
              </div>
            )}

            {error && (
              <div
                role="alert"
                className="mt-4 rounded-lg border border-red-300 bg-red-50 px-3 py-2.5 text-sm font-medium text-red-900 [overflow-wrap:anywhere] dark:border-red-700 dark:bg-red-950 dark:text-red-200"
              >
                {error}
              </div>
            )}

            <form onSubmit={handleSubmit} className="mt-5 flex flex-col gap-4" noValidate={false}>
              <div>
                <label
                  htmlFor="login-email"
                  className="block text-sm font-semibold text-slate-900 dark:text-slate-100"
                >
                  Email
                </label>
                <input
                  id="login-email"
                  name="email"
                  type="email"
                  autoComplete="email"
                  required
                  value={email}
                  onChange={(event) => setEmail(event.target.value)}
                  disabled={submitting}
                  placeholder={demoEmail}
                  className={`mt-1.5 w-full rounded-lg border border-slate-400 bg-white px-3 py-2 text-sm text-slate-900 placeholder:text-slate-500 disabled:opacity-60 dark:border-slate-600 dark:bg-slate-950 dark:text-slate-100 dark:placeholder:text-slate-400 ${FOCUS_RING}`}
                />
              </div>

              <div>
                <label
                  htmlFor="login-password"
                  className="block text-sm font-semibold text-slate-900 dark:text-slate-100"
                >
                  Password
                </label>
                <input
                  id="login-password"
                  name="password"
                  type="password"
                  autoComplete="current-password"
                  required
                  value={password}
                  onChange={(event) => setPassword(event.target.value)}
                  disabled={submitting}
                  className={`mt-1.5 w-full rounded-lg border border-slate-400 bg-white px-3 py-2 text-sm text-slate-900 disabled:opacity-60 dark:border-slate-600 dark:bg-slate-950 dark:text-slate-100 ${FOCUS_RING}`}
                />
              </div>

              <button
                type="submit"
                disabled={submitting}
                className={`mt-1 inline-flex min-h-10 w-full items-center justify-center rounded-lg bg-blue-700 px-4 py-2 text-sm font-semibold text-white hover:bg-blue-800 disabled:cursor-not-allowed disabled:opacity-60 dark:bg-blue-400 dark:text-slate-950 dark:hover:bg-blue-300 ${FOCUS_RING}`}
              >
                {submitting ? "Signing in…" : "Sign in"}
              </button>
            </form>

            <div className="mt-5 rounded-lg border border-slate-200 bg-slate-50 px-3 py-2.5 text-xs leading-relaxed text-slate-700 dark:border-slate-700 dark:bg-slate-950 dark:text-slate-300">
              Demo account:{" "}
              <code className="rounded bg-slate-200 px-1.5 py-0.5 font-mono text-xs font-semibold text-blue-800 [overflow-wrap:anywhere] dark:bg-slate-800 dark:text-blue-300">
                {demoEmail}
              </code>
              . Enter the configured password to sign in.
            </div>
          </section>
        </main>

        <footer className="border-t border-slate-300 bg-white text-sm text-slate-700 dark:border-slate-700 dark:bg-slate-900 dark:text-slate-300">
          <div className="mx-auto flex w-full max-w-6xl flex-wrap items-center justify-between gap-3 px-4 py-4 md:px-6">
            <span>{appName} · Multi-node cookie authentication</span>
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
