import { Head, Link, router, usePage } from "@inertiajs/react";
import { HubConnectionBuilder, HubConnectionState } from "@microsoft/signalr";
import { type FormEvent, useCallback, useEffect, useRef, useState } from "react";

type Tool = { readonly name: string; readonly subsystem: string; readonly description: string };
type Task = { readonly id: number; readonly title: string; readonly done: boolean };
interface AssistantProps {
  readonly appName: string;
  readonly taskCount: number;
  readonly agentName: string;
  readonly realtimeHubPath: string;
  readonly builtInTools: readonly Tool[];
  readonly tasks: readonly Task[];
  [key: string]: unknown;
}
type Batch = {
  tokenId: string;
  round: number;
  requests: readonly {
    requestId: string;
    callId: string;
    functionName: string;
    argumentsJson: string | null;
  }[];
};
type Conn = "idle" | "connecting" | "connected" | "reconnecting";
type Status = "idle" | "Pending" | "Running" | "Waiting" | "Completed" | "Failed" | "Cancelled";
type Dec = { requestId: string; approved: boolean; reason?: string };

const EMPTY_RUN = {
  id: null as string | null,
  status: "idle" as Status,
  text: "",
  fail: null as string | null,
};
const EMPTY_APP = {
  batch: null as Batch | null,
  choices: new Map<string, boolean>() as ReadonlyMap<string, boolean>,
  reason: "",
  busy: false,
  err: null as string | null,
  note: null as string | null,
};
const CARD =
  "rounded-xl border border-slate-300 bg-white p-5 dark:border-slate-700 dark:bg-slate-900";
const BOX =
  "rounded-lg border border-slate-200 bg-slate-50 dark:border-slate-700 dark:bg-slate-950";
const SKIP =
  "sr-only focus:not-sr-only focus:fixed focus:top-2 focus:left-2 focus:z-50 focus:rounded-md focus:bg-blue-700 focus:px-4 focus:py-2 focus:font-semibold focus:text-white dark:focus:bg-blue-400 dark:focus:text-slate-950";
const LOGO =
  "grid h-8 w-8 place-items-center rounded-lg bg-blue-700 text-white dark:bg-blue-400 dark:text-slate-950";
const BADGE =
  "inline-flex items-center gap-1.5 rounded-full border px-3 py-1 text-xs font-semibold";
const MSG = "mt-3 rounded-lg border px-3 py-2 text-sm font-medium";
const NAV =
  "inline-flex min-h-9 items-center rounded-md px-3 py-1.5 text-sm font-medium hover:bg-slate-100 dark:hover:bg-slate-800";
const ACT =
  "inline-flex min-h-9 items-center rounded-md bg-slate-100 px-3 py-1.5 text-sm font-bold text-blue-700 dark:bg-slate-800 dark:text-blue-300";
const CODE =
  "rounded bg-slate-100 px-1.5 py-0.5 font-mono text-xs font-semibold text-blue-800 [overflow-wrap:anywhere] dark:bg-slate-800 dark:text-blue-300";
const SLATE =
  "border-slate-300 bg-slate-100 text-slate-800 dark:border-slate-700 dark:bg-slate-800 dark:text-slate-200";
const GREEN =
  "border-emerald-300 bg-emerald-50 text-emerald-900 dark:border-emerald-700 dark:bg-emerald-950 dark:text-emerald-200";
const AMBER =
  "border-amber-300 bg-amber-50 text-amber-900 dark:border-amber-700 dark:bg-amber-950 dark:text-amber-200";
const RED =
  "border-red-300 bg-red-50 text-red-900 dark:border-red-700 dark:bg-red-950 dark:text-red-200";
const BLUE =
  "border-blue-300 bg-blue-50 text-blue-900 dark:border-blue-700 dark:bg-blue-950 dark:text-blue-200";
const SOLID_OK =
  "border-emerald-700 bg-emerald-700 text-white dark:border-emerald-400 dark:bg-emerald-400 dark:text-slate-950";
const SOLID_NO =
  "border-red-700 bg-red-700 text-white dark:border-red-400 dark:bg-red-400 dark:text-slate-950";
const BTN =
  "inline-flex min-h-10 items-center justify-center rounded-lg px-4 py-2 text-sm font-semibold text-white bg-blue-700 hover:bg-blue-800 disabled:opacity-60 dark:bg-blue-400 dark:text-slate-950";
const IN =
  "mt-1 w-full rounded-lg border border-slate-400 bg-white px-3 py-2 text-sm dark:border-slate-600 dark:bg-slate-950";
const EXAMPLES = [
  ["List routes", "List all registered routes in this app."],
  ["Queue status", "Check the current background queue status."],
  ["List tasks", "List the current tasks in the playground."],
  ["Complete task 1", "Mark task 1 as completed."],
] as const;
const CONN_UI: Record<Conn, readonly [string, string, string]> = {
  idle: ["Disconnected", "bg-slate-500 dark:bg-slate-400", SLATE],
  connecting: ["Connecting…", "bg-slate-500 dark:bg-slate-400", SLATE],
  connected: ["Stream live", "bg-emerald-600 dark:bg-emerald-400", GREEN],
  reconnecting: ["Reconnecting…", "bg-amber-600 dark:bg-amber-400", AMBER],
};
const RUN_CLS: Record<Status, string> = {
  idle: SLATE,
  Pending: SLATE,
  Running: BLUE,
  Waiting: AMBER,
  Completed: GREEN,
  Failed: RED,
  Cancelled: SLATE,
};
const DONE = new Set<Status>(["Completed", "Failed", "Cancelled"]);
const isRec = (v: unknown): v is Record<string, unknown> =>
  typeof v === "object" && v !== null && !Array.isArray(v);
const get = (o: object, key: string): unknown => Object.entries(o).find(([k]) => k === key)?.[1];
const str = (v: unknown): string | null =>
  (typeof v === "string" ? v.trim() : Array.isArray(v) && typeof v[0] === "string" ? v[0] : "") ||
  null;
const readJson = (r: Response): Promise<unknown> => r.json().catch(() => null);
const post = (url: string, body: unknown) =>
  fetch(url, {
    method: "POST",
    headers: { "Content-Type": "application/json", Accept: "application/json" },
    body: JSON.stringify(body),
  });
const fmt = (raw: string | null): string => {
  if (!raw?.trim()) return "{}";
  try {
    return JSON.stringify(JSON.parse(raw), null, 2);
  } catch {
    return raw;
  }
};
const parseErr = (p: unknown): string => {
  const errs = isRec(p) ? get(p, "errors") : null;
  const msg = isRec(errs) ? Object.values(errs).map(str).filter(Boolean).join(" ") : "";
  return (
    msg ||
    (isRec(p) ? (str(get(p, "detail")) ?? str(get(p, "title"))) : null) ||
    "Check your prompt and try again."
  );
};
const parseBatch = (p: unknown): Batch | null => {
  if (!isRec(p)) return null;
  const tokenId = get(p, "tokenId");
  const raw = get(p, "requests");
  if (typeof tokenId !== "string" || !tokenId || !Array.isArray(raw)) return null;
  const requests = raw.flatMap((it): Batch["requests"][number][] => {
    if (!isRec(it)) return [];
    const [requestId, functionName] = [get(it, "requestId"), get(it, "functionName")];
    if (typeof requestId !== "string" || typeof functionName !== "string") return [];
    const [callId, args] = [get(it, "callId"), get(it, "argumentsJson")];
    return [
      {
        requestId,
        callId: typeof callId === "string" ? callId : requestId,
        functionName,
        argumentsJson: typeof args === "string" ? args : null,
      },
    ];
  });
  const round = get(p, "round");
  return requests.length
    ? { tokenId, round: typeof round === "number" ? round : 1, requests }
    : null;
};

export default function Assistant() {
  const { appName, taskCount, agentName, realtimeHubPath, builtInTools, tasks } =
    usePage<AssistantProps>().props;
  const [prompt, setPrompt] = useState("");
  const [promptErr, setPromptErr] = useState<string | null>(null);
  const [busyRun, setBusyRun] = useState(false);
  const [run, setRun] = useState(EMPTY_RUN);
  const [conn, setConn] = useState<Conn>("idle");
  const [app, setApp] = useState(EMPTY_APP);
  const resolvedRef = useRef<Set<string>>(new Set());
  const reloadedRef = useRef<string | null>(null);
  const reloadOnce = useCallback((id: string) => {
    if (reloadedRef.current !== id) {
      reloadedRef.current = id;
      router.reload({ only: ["tasks", "taskCount"] });
    }
  }, []);

  useEffect(() => {
    if (!run.id || !realtimeHubPath) return setConn("idle");
    let off = false;
    const ch = `workflows:${run.id}`;
    const hub = new HubConnectionBuilder()
      .withUrl(realtimeHubPath)
      .withAutomaticReconnect()
      .build();
    const sub = () =>
      !off &&
      hub.state === HubConnectionState.Connected &&
      void hub.invoke("Subscribe", ch).catch(() => undefined);
    const live = (s: Conn) => {
      if (!off) setConn(s);
    };
    hub.on("kern:event", (m: unknown) => {
      if (off || !isRec(m) || get(m, "channel") !== ch) return;
      const [evt, pl] = [get(m, "event"), get(m, "payload")];
      if (evt === "agent.delta" && isRec(pl)) {
        const d = get(pl, "delta");
        if (typeof d === "string" && d) setRun((r) => ({ ...r, text: r.text + d }));
      } else if (evt === "agent.approval_required") {
        const b = parseBatch(pl);
        if (!b || resolvedRef.current.has(b.tokenId)) return;
        setApp((a) => (a.batch?.tokenId === b.tokenId ? a : { ...EMPTY_APP, batch: b }));
        setRun((r) => ({ ...r, status: "Waiting" }));
      }
    });
    hub.onreconnecting(() => live("reconnecting"));
    hub.onreconnected(() => {
      live("connected");
      sub();
    });
    hub.onclose(() => live("idle"));
    setConn("connecting");
    void hub.start().then(
      () => {
        live("connected");
        sub();
      },
      () => live("idle"),
    );
    return () => {
      off = true;
      const stop = () => void hub.stop().catch(() => undefined);
      if (hub.state === HubConnectionState.Connected)
        void hub
          .invoke("Unsubscribe", ch)
          .catch(() => undefined)
          .finally(stop);
      else stop();
    };
  }, [realtimeHubPath, run.id]);

  useEffect(() => {
    const id = run.id;
    if (!id || DONE.has(run.status)) return;
    let off = false;
    const poll = async () => {
      const res = await fetch(`/api/workflows/${encodeURIComponent(id)}`, {
        headers: { Accept: "application/json" },
      }).catch(() => null);
      const d = res?.ok && !off ? await readJson(res) : null;
      const info = isRec(d) ? get(d, "run") : null;
      if (off || !isRec(info)) return;
      const [st, fm] = [get(info, "status"), get(info, "failureMessage")];
      const fail = typeof fm === "string" && fm.trim() ? fm : null;
      if (typeof st === "string" && Object.hasOwn(RUN_CLS, st) && st !== "idle") {
        const status = st as Status;
        setRun((r) => ({ ...r, status, fail: fail ?? r.fail }));
        if (DONE.has(status)) {
          setApp((a) => ({ ...a, batch: null }));
          reloadOnce(id);
        }
      } else if (fail) setRun((r) => ({ ...r, fail }));
    };
    void poll();
    const timer = window.setInterval(() => void poll(), 1500);
    return () => {
      off = true;
      window.clearInterval(timer);
    };
  }, [reloadOnce, run.id, run.status]);

  async function onSubmit(e: FormEvent<HTMLFormElement>) {
    e.preventDefault();
    if (busyRun) return;
    setBusyRun(true);
    setPromptErr(null);
    setApp((a) => ({ ...a, err: null, note: null }));
    const res = await post("/api/assistant/runs", { prompt }).catch(() => null);
    setBusyRun(false);
    if (!res) return setPromptErr("Network error while starting run.");
    const data = await readJson(res);
    if (res.status === 400 || res.status === 422) return setPromptErr(parseErr(data));
    if (!res.ok) return setPromptErr(`Request failed (${res.status}).`);
    const id = isRec(data) ? get(data, "runId") : null;
    if (typeof id !== "string" || !id) return setPromptErr("Missing runId in response.");
    resolvedRef.current.clear();
    reloadedRef.current = null;
    setApp(EMPTY_APP);
    setRun({ id, status: "Pending", text: "", fail: null });
  }

  const mkDec = (requestId: string, approved: boolean): Dec =>
    app.reason.trim()
      ? { requestId, approved, reason: app.reason.trim() }
      : { requestId, approved };

  async function send(tokenId: string, decisions: readonly Dec[]) {
    if (app.busy) return;
    setApp((a) => ({ ...a, busy: true, err: null, note: null }));
    const res = await post(`/api/assistant/approvals/${encodeURIComponent(tokenId)}`, {
      decisions,
    }).catch(() => null);
    if (!res)
      return setApp((a) => ({ ...a, busy: false, err: "Network error submitting approval." }));
    const data = await readJson(res);
    if (!res.ok) {
      const msg =
        (isRec(data) ? str(get(data, "reason")) : null) ?? `Approval failed (${res.status}).`;
      return setApp((a) => ({ ...a, busy: false, err: msg }));
    }
    resolvedRef.current.add(tokenId);
    setApp({ ...EMPTY_APP, note: "Decision submitted. Resuming workflow…" });
    setRun((r) => ({ ...r, status: "Running" }));
  }

  function submitBatch() {
    if (!app.batch) return;
    const decs = app.batch.requests.flatMap((r) => {
      const c = app.choices.get(r.requestId);
      return c === undefined ? [] : [mkDec(r.requestId, c)];
    });
    if (decs.length !== app.batch.requests.length)
      return setApp((a) => ({ ...a, err: "Select Approve or Reject for every request." }));
    void send(app.batch.tokenId, decs);
  }

  const [connLabel, connDot, connCls] = CONN_UI[conn];
  const single = app.batch?.requests.length === 1;
  const allDecided = app.batch?.requests.every((r) => app.choices.has(r.requestId)) ?? false;

  return (
    <>
      <Head title={`${appName} — Assistant`} />
      <div className="min-h-screen flex flex-col bg-slate-50 text-slate-900 dark:bg-slate-950 dark:text-slate-100">
        <a href="#main-content" className={SKIP}>
          Skip to main content
        </a>
        <header className="border-b border-slate-300 bg-white dark:border-slate-700 dark:bg-slate-900">
          <div className="mx-auto flex max-w-6xl flex-wrap items-center justify-between gap-3 px-4 py-3 md:px-6">
            <div className="flex items-center gap-2 font-bold">
              <span aria-hidden="true" className={LOGO}>
                K
              </span>
              {appName}
            </div>
            <nav aria-label="Primary navigation" className="flex flex-wrap gap-2">
              <Link href="/" className={NAV}>
                Home
              </Link>
              <Link href="/tasks" className={NAV}>
                Tasks ({taskCount})
              </Link>
              <Link href="/assistant" aria-current="page" className={ACT}>
                Assistant
              </Link>
              <a href="/ssr" className={NAV}>
                SSR
              </a>
            </nav>
          </div>
        </header>
        <main
          id="main-content"
          className="mx-auto flex w-full max-w-6xl flex-1 flex-col gap-6 px-4 py-6 md:px-6"
        >
          <section aria-labelledby="assistant-h" className={CARD}>
            <div className="flex flex-wrap items-start justify-between gap-3">
              <div className="min-w-0">
                <p className="text-xs font-bold uppercase tracking-wider text-blue-700 dark:text-blue-300">
                  Kern.AI · Workflow · SignalR
                </p>
                <h1 id="assistant-h" className="mt-1 text-2xl font-bold md:text-3xl">
                  Task Assistant
                </h1>
                <p className="mt-1 text-sm text-slate-700 dark:text-slate-300">
                  Agent <code className={CODE}>{agentName}</code> streams over SignalR and pauses
                  for approval.
                </p>
              </div>
              <div className="flex flex-wrap gap-2">
                <span className={`${BADGE} ${RUN_CLS[run.status]}`}>Run: {run.status}</span>
                <span className={`${BADGE} ${connCls}`}>
                  <span aria-hidden="true" className={`h-2 w-2 rounded-full ${connDot}`} />
                  {connLabel}
                </span>
              </div>
            </div>
          </section>
          <div className="grid min-w-0 gap-6 lg:grid-cols-[minmax(0,2fr)_minmax(0,1fr)]">
            <div className="flex min-w-0 flex-col gap-6">
              <section aria-labelledby="prompt-h" className={CARD}>
                <h2 id="prompt-h" className="text-lg font-bold">
                  Ask the assistant
                </h2>
                <div className="mt-3 flex flex-wrap gap-2">
                  {EXAMPLES.map(([l, t]) => (
                    <button
                      key={l}
                      type="button"
                      onClick={() => {
                        setPrompt(t);
                        setPromptErr(null);
                      }}
                      className={`min-h-8 rounded-md border px-2.5 py-1 text-xs font-semibold ${SLATE}`}
                    >
                      {l}
                    </button>
                  ))}
                </div>
                <form onSubmit={onSubmit} className="mt-4 flex flex-col gap-3">
                  <label htmlFor="prompt" className="block text-sm font-semibold">
                    Prompt
                  </label>
                  <textarea
                    id="prompt"
                    rows={3}
                    maxLength={500}
                    value={prompt}
                    onChange={(e) => setPrompt(e.target.value)}
                    placeholder="Ask to list routes, queue status, tasks, or complete a task…"
                    aria-invalid={promptErr !== null}
                    aria-describedby={promptErr ? "prompt-err" : undefined}
                    className={IN}
                  />
                  <p className="-mt-2 text-right text-xs text-slate-600 dark:text-slate-400">
                    {prompt.length}/500
                  </p>
                  {promptErr && (
                    <p id="prompt-err" role="alert" className={`${MSG} ${RED}`}>
                      {promptErr}
                    </p>
                  )}
                  <div className="flex flex-wrap items-center gap-3">
                    <button type="submit" disabled={busyRun} className={BTN}>
                      {busyRun ? "Starting…" : "Run assistant"}
                    </button>
                    {run.id && <code className={CODE}>{run.id}</code>}
                  </div>
                </form>
              </section>
              <section aria-labelledby="resp-h" className={CARD}>
                <h2 id="resp-h" className="text-lg font-bold">
                  Streamed response
                </h2>
                <div
                  aria-live="polite"
                  className={`mt-3 min-h-24 whitespace-pre-wrap p-4 text-sm [overflow-wrap:anywhere] ${BOX}`}
                >
                  {run.text ||
                    (run.id ? "Waiting for streamed output…" : "Submit a prompt to start a run.")}
                </div>
                {run.fail && (
                  <p role="alert" className={`${MSG} [overflow-wrap:anywhere] ${RED}`}>
                    {run.fail}
                  </p>
                )}
                {app.note && (
                  <p aria-live="polite" className={`${MSG} ${GREEN}`}>
                    {app.note}
                  </p>
                )}
              </section>
              {app.batch && (
                <section
                  aria-labelledby="app-h"
                  className="rounded-xl border border-amber-400 bg-amber-50 p-5 dark:border-amber-600 dark:bg-amber-950/60"
                >
                  <h2 id="app-h" className="text-lg font-bold text-amber-950 dark:text-amber-100">
                    Approval required (round {app.batch.round})
                  </h2>
                  <div className="mt-3 flex flex-col gap-3">
                    {app.batch.requests.map((req) => (
                      <article
                        key={req.requestId}
                        className="rounded-lg border border-amber-300 bg-white p-4 dark:border-amber-700 dark:bg-slate-900"
                      >
                        <div className="flex flex-wrap justify-between gap-2">
                          <code className={CODE}>{req.functionName}</code>
                          <span className="font-mono text-xs [overflow-wrap:anywhere]">
                            {req.callId}
                          </span>
                        </div>
                        <pre className={`mt-2 overflow-x-auto p-3 font-mono text-xs ${BOX}`}>
                          {fmt(req.argumentsJson)}
                        </pre>
                        <div className="mt-3 flex flex-wrap gap-2">
                          {([true, false] as const).map((ok) => (
                            <button
                              key={ok ? "y" : "n"}
                              type="button"
                              disabled={app.busy}
                              aria-pressed={
                                single ? undefined : app.choices.get(req.requestId) === ok
                              }
                              onClick={() =>
                                single && app.batch
                                  ? void send(app.batch.tokenId, [mkDec(req.requestId, ok)])
                                  : setApp((a) => ({
                                      ...a,
                                      choices: new Map(a.choices).set(req.requestId, ok),
                                    }))
                              }
                              className={`min-h-9 rounded-md border px-3 py-1.5 text-xs font-semibold disabled:opacity-60 ${single || app.choices.get(req.requestId) === ok ? (ok ? SOLID_OK : SOLID_NO) : ok ? GREEN : RED}`}
                            >
                              {single && app.busy ? "Submitting…" : ok ? "Approve" : "Reject"}
                            </button>
                          ))}
                        </div>
                      </article>
                    ))}
                  </div>
                  <label htmlFor="reason" className="mt-3 block text-xs font-semibold">
                    Optional note
                  </label>
                  <input
                    id="reason"
                    type="text"
                    maxLength={200}
                    value={app.reason}
                    onChange={(e) => setApp((a) => ({ ...a, reason: e.target.value }))}
                    placeholder="Add context…"
                    className={IN}
                  />
                  {app.err && (
                    <p role="alert" className={`${MSG} ${RED}`}>
                      {app.err}
                    </p>
                  )}
                  {!single && (
                    <button
                      type="button"
                      disabled={app.busy || !allDecided}
                      onClick={submitBatch}
                      className={`mt-4 ${BTN}`}
                    >
                      {app.busy ? "Submitting…" : "Submit decisions"}
                    </button>
                  )}
                </section>
              )}
            </div>
            <aside className="flex min-w-0 flex-col gap-6">
              <section aria-labelledby="tasks-h" className={CARD}>
                <div className="flex items-center justify-between">
                  <h2 id="tasks-h" className="font-bold">
                    Tasks ({tasks.length})
                  </h2>
                  <Link
                    href="/tasks"
                    className="text-xs text-blue-700 underline dark:text-blue-300"
                  >
                    Manage
                  </Link>
                </div>
                {tasks.length === 0 ? (
                  <p className="mt-2 text-sm text-slate-600 dark:text-slate-400">No tasks yet.</p>
                ) : (
                  <ul className="mt-3 space-y-2">
                    {tasks.map((t) => (
                      <li
                        key={t.id}
                        className={`flex items-start justify-between gap-2 px-3 py-2 text-sm ${BOX}`}
                      >
                        <span
                          className={`min-w-0 [overflow-wrap:anywhere] ${t.done ? "line-through opacity-75" : "font-medium"}`}
                        >
                          #{t.id} {t.title}
                        </span>
                        <span
                          className={`shrink-0 rounded px-1.5 py-0.5 text-xs font-semibold ${t.done ? GREEN : SLATE}`}
                        >
                          {t.done ? "Done" : "Open"}
                        </span>
                      </li>
                    ))}
                  </ul>
                )}
              </section>
              <section aria-labelledby="tools-h" className={CARD}>
                <h2 id="tools-h" className="font-bold">
                  Built-in tools ({builtInTools.length})
                </h2>
                <ul className="mt-3 space-y-2">
                  {builtInTools.map((tool) => (
                    <li key={tool.name} className={`p-3 ${BOX}`}>
                      <div className="flex flex-wrap justify-between gap-1">
                        <code className={CODE}>{tool.name}</code>
                        <span className={`rounded px-1.5 py-0.5 text-xs ${SLATE}`}>
                          {tool.subsystem}
                        </span>
                      </div>
                      <p className="mt-1 text-xs opacity-90 [overflow-wrap:anywhere]">
                        {tool.description}
                      </p>
                    </li>
                  ))}
                </ul>
              </section>
            </aside>
          </div>
        </main>
        <footer className="border-t border-slate-300 bg-white px-4 py-4 text-sm dark:border-slate-700 dark:bg-slate-900">
          <div className="mx-auto flex max-w-6xl flex-wrap justify-between gap-3">
            <span>{appName} · Bootstrap/AppOptions.cs</span>
            <span className="flex gap-4 text-blue-700 underline dark:text-blue-300">
              <a href="/api/ping">API Ping</a>
              <a href="/up">Health Check</a>
            </span>
          </div>
        </footer>
      </div>
    </>
  );
}
