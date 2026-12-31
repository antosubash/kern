import { router } from "@inertiajs/react";
import { type FormEvent, useState } from "react";

export interface AccountPasskeyItem {
  readonly credentialId: string;
  readonly name: string | null;
  readonly signCount: number;
  readonly createdAt: string;
  readonly lastUsedAt: string | null;
}

export interface AccountSecuritySummary {
  readonly totpEnabled: boolean;
  readonly remainingRecoveryCodes: number;
  readonly totpConfirmedAt: string | null;
  readonly stepUpFresh: boolean;
  readonly passkeys: readonly AccountPasskeyItem[];
}

interface Props {
  readonly security: AccountSecuritySummary;
}

const FOCUS_RING =
  "focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-blue-700 dark:focus-visible:outline-blue-400";
const CARD =
  "rounded-xl border border-slate-300 bg-white p-5 dark:border-slate-700 dark:bg-slate-900 md:p-7";
const BTN_PRIMARY = `inline-flex min-h-9 items-center justify-center rounded-lg bg-blue-700 px-3.5 py-1.5 text-sm font-semibold text-white hover:bg-blue-800 disabled:cursor-not-allowed disabled:opacity-60 dark:bg-blue-400 dark:text-slate-950 dark:hover:bg-blue-300 ${FOCUS_RING}`;
const BTN_SECONDARY = `inline-flex min-h-9 items-center justify-center rounded-lg border border-slate-300 bg-slate-100 px-3.5 py-1.5 text-sm font-semibold text-slate-900 hover:bg-slate-200 disabled:cursor-not-allowed disabled:opacity-60 dark:border-slate-600 dark:bg-slate-800 dark:text-slate-100 dark:hover:bg-slate-700 ${FOCUS_RING}`;
const BTN_DANGER = `inline-flex min-h-9 items-center justify-center rounded-lg border border-red-300 bg-red-50 px-3.5 py-1.5 text-sm font-semibold text-red-900 hover:bg-red-100 disabled:cursor-not-allowed disabled:opacity-60 dark:border-red-700 dark:bg-red-950 dark:text-red-200 dark:hover:bg-red-900 ${FOCUS_RING}`;
const INPUT = `w-full rounded-lg border border-slate-400 bg-white px-3 py-2 text-sm text-slate-900 disabled:opacity-60 dark:border-slate-600 dark:bg-slate-950 dark:text-slate-100 ${FOCUS_RING}`;

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function readStringField(payload: unknown, keys: readonly string[]): string | null {
  if (!isRecord(payload)) return null;
  for (const key of keys) {
    for (const [entryKey, value] of Object.entries(payload)) {
      if (entryKey === key && typeof value === "string" && value.trim().length > 0) {
        return value.trim();
      }
    }
  }
  return null;
}

function readStringArray(payload: unknown, key: string): readonly string[] {
  if (!isRecord(payload)) return [];
  for (const [entryKey, value] of Object.entries(payload)) {
    if (entryKey === key && Array.isArray(value)) {
      return value.filter((item): item is string => typeof item === "string");
    }
  }
  return [];
}

async function readJsonSafe(response: Response): Promise<unknown> {
  try {
    return await response.json();
  } catch {
    return null;
  }
}

export function AccountSecurityPanel({ security }: Props) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [stepUpPassword, setStepUpPassword] = useState("");
  const [pendingSecret, setPendingSecret] = useState<string | null>(null);
  const [pendingUri, setPendingUri] = useState<string | null>(null);
  const [totpCode, setTotpCode] = useState("");
  const [recoveryCodes, setRecoveryCodes] = useState<readonly string[]>([]);

  async function runRequest(
    url: string,
    init: RequestInit,
    onSuccess: (data: unknown) => void,
    fallbackError: string,
  ) {
    if (busy) return;
    setBusy(true);
    setError(null);
    setNotice(null);
    try {
      const response = await fetch(url, {
        ...init,
        headers: {
          Accept: "application/json",
          ...(init.body ? { "Content-Type": "application/json" } : {}),
        },
      });
      if (response.status === 401) {
        setError(
          readStringField(await readJsonSafe(response), ["error"]) ?? "Authentication failed.",
        );
        return;
      }
      const data = await readJsonSafe(response);
      if (!response.ok) {
        setError(
          readStringField(data, ["error", "detail", "message", "title"]) ??
            `${fallbackError} (HTTP ${response.status}).`,
        );
        return;
      }
      onSuccess(data);
    } catch {
      setError(`${fallbackError} due to a network error.`);
    } finally {
      setBusy(false);
    }
  }

  function handleStepUp(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    void runRequest(
      "/api/auth/step-up",
      { method: "POST", body: JSON.stringify({ password: stepUpPassword }) },
      () => {
        setStepUpPassword("");
        setNotice("Re-authentication confirmed.");
        router.reload({ only: ["security", "sessions", "currentSessionId"] });
      },
      "Re-authentication failed",
    );
  }

  function handleStartTotp() {
    void runRequest(
      "/api/auth/totp/enroll",
      { method: "POST" },
      (data) => {
        const secret = readStringField(data, ["sharedSecretBase32"]);
        const uri = readStringField(data, ["provisioningUri"]);
        setPendingSecret(secret);
        setPendingUri(uri);
        setRecoveryCodes([]);
        setNotice("Scan or enter the setup key below, then confirm with a 6-digit code.");
      },
      "Could not start authenticator setup",
    );
  }

  function handleConfirmTotp(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    void runRequest(
      "/api/auth/totp/confirm",
      { method: "POST", body: JSON.stringify({ code: totpCode.trim() }) },
      (data) => {
        setTotpCode("");
        setPendingSecret(null);
        setPendingUri(null);
        setRecoveryCodes(readStringArray(data, "recoveryCodes"));
        setNotice("Two-factor authentication enabled. Other sessions have been signed out.");
        router.reload({ only: ["security", "sessions"] });
      },
      "Could not confirm verification code",
    );
  }

  function handleRegenerateCodes() {
    void runRequest(
      "/api/auth/totp/recovery/regenerate",
      { method: "POST" },
      (data) => {
        setRecoveryCodes(readStringArray(data, "recoveryCodes"));
        setNotice("Generated new recovery codes. Save them now; previous codes no longer work.");
        router.reload({ only: ["security"] });
      },
      "Could not regenerate recovery codes",
    );
  }

  function handleDisableTotp() {
    void runRequest(
      "/api/auth/totp",
      { method: "DELETE" },
      () => {
        setRecoveryCodes([]);
        setNotice("Two-factor authentication disabled. Other sessions have been signed out.");
        router.reload({ only: ["security", "sessions"] });
      },
      "Could not disable two-factor authentication",
    );
  }

  function handleRemovePasskey(credentialId: string) {
    void runRequest(
      `/api/auth/passkeys/${encodeURIComponent(credentialId)}`,
      { method: "DELETE" },
      () => {
        setNotice("Passkey removed. Other sessions have been signed out.");
        router.reload({ only: ["security", "sessions"] });
      },
      "Could not remove passkey",
    );
  }

  return (
    <section aria-labelledby="security-heading" className={CARD}>
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h2 id="security-heading" className="text-xl font-bold text-slate-900 dark:text-slate-100">
          Security, Two-Factor &amp; Passkeys
        </h2>
        <span
          className={`inline-flex items-center rounded-full border px-2.5 py-0.5 text-xs font-semibold ${
            security.stepUpFresh
              ? "border-emerald-300 bg-emerald-50 text-emerald-900 dark:border-emerald-700 dark:bg-emerald-950 dark:text-emerald-200"
              : "border-amber-300 bg-amber-50 text-amber-900 dark:border-amber-700 dark:bg-amber-950 dark:text-amber-200"
          }`}
        >
          {security.stepUpFresh ? "Step-up verified" : "Re-auth required"}
        </span>
      </div>

      {error && (
        <div
          role="alert"
          className="mt-4 rounded-lg border border-red-300 bg-red-50 px-3 py-2.5 text-sm font-medium text-red-900 [overflow-wrap:anywhere] dark:border-red-700 dark:bg-red-950 dark:text-red-200"
        >
          {error}
        </div>
      )}
      {notice && (
        <div
          role="status"
          className="mt-4 rounded-lg border border-emerald-300 bg-emerald-50 px-3 py-2.5 text-sm font-medium text-emerald-900 dark:border-emerald-700 dark:bg-emerald-950 dark:text-emerald-200"
        >
          {notice}
        </div>
      )}

      {!security.stepUpFresh && (
        <form onSubmit={handleStepUp} className="mt-4 flex flex-wrap items-end gap-3">
          <div className="min-w-48 flex-1">
            <label
              htmlFor="step-up-password"
              className="block text-sm font-semibold text-slate-900 dark:text-slate-100"
            >
              Confirm password for security changes
            </label>
            <input
              id="step-up-password"
              type="password"
              autoComplete="current-password"
              required
              value={stepUpPassword}
              onChange={(event) => setStepUpPassword(event.target.value)}
              disabled={busy}
              className={`mt-1 ${INPUT}`}
            />
          </div>
          <button type="submit" disabled={busy} className={BTN_PRIMARY}>
            Confirm password
          </button>
        </form>
      )}

      <div className="mt-5 grid gap-5 md:grid-cols-2">
        <div className="rounded-lg border border-slate-200 bg-slate-50 p-4 dark:border-slate-700 dark:bg-slate-950">
          <h3 className="text-base font-bold text-slate-900 dark:text-slate-100">
            Authenticator App (TOTP)
          </h3>
          <p className="mt-1 text-sm text-slate-700 dark:text-slate-300">
            {security.totpEnabled
              ? `Enabled · ${security.remainingRecoveryCodes} recovery codes remaining`
              : "Not enabled"}
          </p>

          <div className="mt-4 flex flex-wrap gap-2">
            {!security.totpEnabled && !pendingSecret && (
              <button
                type="button"
                onClick={handleStartTotp}
                disabled={busy}
                className={BTN_PRIMARY}
              >
                Set up authenticator
              </button>
            )}
            {security.totpEnabled && (
              <>
                <button
                  type="button"
                  onClick={handleRegenerateCodes}
                  disabled={busy}
                  className={BTN_SECONDARY}
                >
                  Regenerate codes
                </button>
                <button
                  type="button"
                  onClick={handleDisableTotp}
                  disabled={busy}
                  className={BTN_DANGER}
                >
                  Disable TOTP
                </button>
              </>
            )}
          </div>

          {pendingSecret && (
            <form onSubmit={handleConfirmTotp} className="mt-4 flex flex-col gap-3">
              <div>
                <p className="text-xs font-semibold uppercase tracking-wide text-slate-600 dark:text-slate-400">
                  Setup key
                </p>
                <code className="mt-1 block rounded bg-white px-2.5 py-1.5 font-mono text-xs font-semibold text-blue-800 [overflow-wrap:anywhere] dark:bg-slate-900 dark:text-blue-300">
                  {pendingSecret}
                </code>
                {pendingUri && (
                  <p className="mt-1 break-all font-mono text-[11px] text-slate-600 dark:text-slate-400">
                    {pendingUri}
                  </p>
                )}
              </div>
              <div>
                <label
                  htmlFor="totp-confirm-code"
                  className="block text-sm font-semibold text-slate-900 dark:text-slate-100"
                >
                  6-digit code
                </label>
                <input
                  id="totp-confirm-code"
                  inputMode="numeric"
                  autoComplete="one-time-code"
                  required
                  value={totpCode}
                  onChange={(event) => setTotpCode(event.target.value)}
                  disabled={busy}
                  className={`mt-1 ${INPUT}`}
                />
              </div>
              <button type="submit" disabled={busy} className={BTN_PRIMARY}>
                Enable two-factor
              </button>
            </form>
          )}

          {recoveryCodes.length > 0 && (
            <div className="mt-4 rounded-lg border border-amber-300 bg-amber-50 p-3 dark:border-amber-700 dark:bg-amber-950">
              <p className="text-xs font-bold uppercase tracking-wide text-amber-900 dark:text-amber-200">
                Save these one-time recovery codes
              </p>
              <ul className="mt-2 grid grid-cols-1 gap-1 font-mono text-xs text-amber-950 sm:grid-cols-2 dark:text-amber-100">
                {recoveryCodes.map((code) => (
                  <li key={code}>{code}</li>
                ))}
              </ul>
            </div>
          )}
        </div>

        <div className="rounded-lg border border-slate-200 bg-slate-50 p-4 dark:border-slate-700 dark:bg-slate-950">
          <h3 className="text-base font-bold text-slate-900 dark:text-slate-100">Passkeys</h3>
          {security.passkeys.length === 0 ? (
            <p className="mt-1 text-sm text-slate-700 dark:text-slate-300">
              No passkeys registered yet.
            </p>
          ) : (
            <ul className="mt-3 divide-y divide-slate-200 dark:divide-slate-800">
              {security.passkeys.map((passkey) => (
                <li
                  key={passkey.credentialId}
                  className="flex flex-wrap items-center justify-between gap-2 py-2.5"
                >
                  <div className="min-w-0">
                    <p className="text-sm font-semibold text-slate-900 [overflow-wrap:anywhere] dark:text-slate-100">
                      {passkey.name ?? "Passkey"}
                    </p>
                    <p className="text-xs text-slate-600 dark:text-slate-400">
                      Sign count: {passkey.signCount}
                    </p>
                  </div>
                  <button
                    type="button"
                    onClick={() => handleRemovePasskey(passkey.credentialId)}
                    disabled={busy}
                    className={BTN_DANGER}
                  >
                    Remove
                  </button>
                </li>
              ))}
            </ul>
          )}
        </div>
      </div>
    </section>
  );
}
