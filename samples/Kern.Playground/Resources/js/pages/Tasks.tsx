import { Deferred, Head, Link, router, usePage } from "@inertiajs/react";
import { type FormEvent, useState } from "react";
import {
  CursorPaginationControls,
  OffsetPaginationControls,
  TaskPaginationToolbar,
} from "../components/PaginationControls";
import { type KernLiveStatus, useKernLive } from "../lib/useKernLive";
import type {
  TasksPageProps as GeneratedTasksPageProps,
  TaskListQueryProps,
} from "../types/kern.generated";

interface TasksPageProps extends Omit<GeneratedTasksPageProps, "stats" | "tips" | "summary"> {
  readonly stats?: GeneratedTasksPageProps["stats"];
  readonly tips?: GeneratedTasksPageProps["tips"];
  readonly summary?: GeneratedTasksPageProps["summary"];
  [key: string]: unknown;
}

interface FormErrors {
  title: string | null;
  notes: string | null;
  form: string | null;
}

const EMPTY_ERRORS: FormErrors = {
  title: null,
  notes: null,
  form: null,
};

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

function firstString(value: unknown): string | null {
  if (typeof value === "string" && value.trim().length > 0) {
    return value;
  }
  if (Array.isArray(value)) {
    const first = value.find((entry): entry is string => typeof entry === "string");
    return first ?? null;
  }
  return null;
}

function readProperty(obj: object, key: string): unknown {
  for (const [entryKey, value] of Object.entries(obj)) {
    if (entryKey === key) {
      return value;
    }
  }
  return undefined;
}

function parseValidationErrors(payload: unknown): FormErrors {
  if (!isRecord(payload)) {
    return {
      title: null,
      notes: null,
      form: "Unable to create task. Please check your input and try again.",
    };
  }

  let titleError: string | null = null;
  let notesError: string | null = null;
  let generalError: string | null = null;

  const rawErrors = readProperty(payload, "errors");
  if (isRecord(rawErrors)) {
    for (const [key, value] of Object.entries(rawErrors)) {
      const message = firstString(value);
      if (!message) {
        continue;
      }
      const normalized = key.toLowerCase();
      if (normalized === "title" || normalized === "$.title") {
        titleError = message;
      } else if (normalized === "notes" || normalized === "$.notes") {
        notesError = message;
      } else {
        generalError = generalError ? `${generalError} ${message}` : message;
      }
    }
  }

  if (!titleError && !notesError && !generalError) {
    generalError =
      firstString(readProperty(payload, "detail")) ??
      firstString(readProperty(payload, "title")) ??
      "Unable to create task. Please check your input and try again.";
  }

  return {
    title: titleError,
    notes: notesError,
    form: generalError,
  };
}

function formatUtcTimestamp(iso: string): string {
  const parsed = new Date(iso);
  if (Number.isNaN(parsed.getTime())) {
    return iso;
  }
  return parsed.toISOString().slice(0, 16).replace("T", " ");
}

const LIVE_STATUS_DISPLAY: Record<
  Exclude<KernLiveStatus, "idle">,
  { readonly label: string; readonly dotClass: string; readonly badgeClass: string }
> = {
  connected: {
    label: "Live",
    dotClass: "bg-emerald-600 dark:bg-emerald-400",
    badgeClass:
      "border-emerald-300 bg-emerald-50 text-emerald-900 dark:border-emerald-700 dark:bg-emerald-950 dark:text-emerald-200",
  },
  reconnecting: {
    label: "Reconnecting…",
    dotClass: "bg-amber-600 dark:bg-amber-400",
    badgeClass:
      "border-amber-300 bg-amber-50 text-amber-900 dark:border-amber-700 dark:bg-amber-950 dark:text-amber-200",
  },
  connecting: {
    label: "Connecting…",
    dotClass: "bg-slate-500 dark:bg-slate-400",
    badgeClass:
      "border-slate-300 bg-slate-100 text-slate-800 dark:border-slate-700 dark:bg-slate-800 dark:text-slate-200",
  },
};

export default function Tasks() {
  const { props } = usePage<TasksPageProps>();
  const { appName, taskCount, tasks, cursorTasks, query, stats, tips, summary } = props;
  const liveStatus = useKernLive();
  const liveBadge = liveStatus === "idle" ? null : LIVE_STATUS_DISPLAY[liveStatus];
  const visibleTasks = query.mode === "cursor" ? (cursorTasks?.items ?? []) : (tasks?.items ?? []);

  const [title, setTitle] = useState("");
  const [notes, setNotes] = useState("");
  const [errors, setErrors] = useState<FormErrors>(EMPTY_ERRORS);
  const [submitting, setSubmitting] = useState(false);
  const [loadingTips, setLoadingTips] = useState(false);
  const [statusMessage, setStatusMessage] = useState<string | null>(null);

  function handleQueryChange(patch: Partial<TaskListQueryProps>) {
    const next: TaskListQueryProps = { ...query, ...patch };
    router.get("/tasks", {
      mode: next.mode,
      sort: next.sort,
      dir: next.dir,
      perPage: String(next.perPage),
    });
  }

  async function handleSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (submitting) {
      return;
    }

    setSubmitting(true);
    setErrors(EMPTY_ERRORS);
    setStatusMessage(null);

    try {
      const response = await fetch("/tasks", {
        method: "POST",
        headers: {
          "Content-Type": "application/json",
          Accept: "application/json, text/html",
        },
        body: JSON.stringify({
          title,
          notes: notes.trim().length > 0 ? notes : null,
        }),
      });

      if (response.status === 400 || response.status === 422) {
        let payload: unknown = null;
        try {
          payload = await response.json();
        } catch {
          payload = null;
        }
        setErrors(parseValidationErrors(payload));
        return;
      }

      if (!response.ok) {
        setErrors({
          title: null,
          notes: null,
          form: `Request failed with status ${response.status}. Please try again.`,
        });
        return;
      }

      setTitle("");
      setNotes("");
      setStatusMessage("Task added.");
      router.reload({ only: ["tasks", "cursorTasks", "stats", "summary", "taskCount"] });
    } catch {
      setErrors({
        title: null,
        notes: null,
        form: "Network error while saving task. Please try again.",
      });
    } finally {
      setSubmitting(false);
    }
  }

  function handleLoadTips() {
    if (loadingTips) {
      return;
    }
    setLoadingTips(true);
    router.reload({
      only: ["tips"],
      onFinish() {
        setLoadingTips(false);
      },
    });
  }

  return (
    <>
      <Head title={`${appName} — Tasks`} />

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
              <Link
                href="/"
                className="inline-flex min-h-9 items-center rounded-md px-3 py-1.5 text-sm font-medium text-slate-800 hover:bg-slate-100 dark:text-slate-200 dark:hover:bg-slate-800"
              >
                Home
              </Link>
              <Link
                href="/tasks"
                aria-current="page"
                className="inline-flex min-h-9 items-center rounded-md bg-slate-100 px-3 py-1.5 text-sm font-bold text-blue-700 dark:bg-slate-800 dark:text-blue-300"
              >
                Tasks ({taskCount})
              </Link>
              <a
                href="/ssr"
                className="inline-flex min-h-9 items-center rounded-md px-3 py-1.5 text-sm font-medium text-slate-800 hover:bg-slate-100 dark:text-slate-200 dark:hover:bg-slate-800"
              >
                SSR
              </a>
            </nav>
          </div>
        </header>

        <main
          id="main-content"
          className="mx-auto flex w-full max-w-6xl flex-1 flex-col gap-6 px-4 py-6 md:px-6 md:py-8"
        >
          <section aria-labelledby="tasks-title" className="flex flex-col gap-2">
            <p className="text-xs font-bold uppercase tracking-wider text-blue-700 dark:text-blue-300">
              Always · Deferred · Optional · Lazy Props
            </p>
            <div className="flex flex-wrap items-baseline justify-between gap-2">
              <div className="flex flex-wrap items-center gap-2.5">
                <h1
                  id="tasks-title"
                  className="text-2xl font-bold leading-tight text-slate-900 dark:text-slate-100 md:text-3xl"
                >
                  Tasks
                </h1>
                {liveBadge ? (
                  <span
                    role="status"
                    aria-live="polite"
                    className={`inline-flex items-center gap-1.5 rounded-full border px-2.5 py-0.5 text-xs font-semibold ${liveBadge.badgeClass}`}
                  >
                    <span
                      aria-hidden="true"
                      className={`h-2 w-2 rounded-full ${liveBadge.dotClass}`}
                    />
                    {liveBadge.label}
                  </span>
                ) : null}
              </div>
              <p className="text-sm font-semibold text-slate-700 dark:text-slate-300">
                {summary ?? `${taskCount} total tasks`}
              </p>
            </div>
          </section>

          <section aria-labelledby="stats-heading">
            <h2 id="stats-heading" className="sr-only">
              Task statistics (deferred prop)
            </h2>
            <Deferred
              data="stats"
              fallback={
                <div className="rounded-xl border border-slate-300 bg-white p-4 text-sm text-slate-700 dark:border-slate-700 dark:bg-slate-900 dark:text-slate-300">
                  Loading deferred statistics…
                </div>
              }
            >
              {stats ? (
                <div className="grid gap-3 sm:grid-cols-3">
                  <div className="rounded-xl border border-slate-300 bg-white p-4 dark:border-slate-700 dark:bg-slate-900">
                    <p className="text-xs font-bold uppercase tracking-wide text-slate-600 dark:text-slate-300">
                      Total
                    </p>
                    <p className="mt-1 text-2xl font-bold tabular-nums text-slate-900 dark:text-slate-100">
                      {stats.total}
                    </p>
                  </div>
                  <div className="rounded-xl border border-slate-300 bg-white p-4 dark:border-slate-700 dark:bg-slate-900">
                    <p className="text-xs font-bold uppercase tracking-wide text-emerald-800 dark:text-emerald-300">
                      Completed
                    </p>
                    <p className="mt-1 text-2xl font-bold tabular-nums text-emerald-900 dark:text-emerald-200">
                      {stats.completed}
                    </p>
                  </div>
                  <div className="rounded-xl border border-slate-300 bg-white p-4 dark:border-slate-700 dark:bg-slate-900">
                    <p className="text-xs font-bold uppercase tracking-wide text-amber-900 dark:text-amber-300">
                      Pending
                    </p>
                    <p className="mt-1 text-2xl font-bold tabular-nums text-amber-900 dark:text-amber-200">
                      {stats.pending}
                    </p>
                  </div>
                </div>
              ) : null}
            </Deferred>
          </section>

          <div className="grid gap-6 lg:grid-cols-3">
            <section
              aria-labelledby="create-task-heading"
              className="rounded-xl border border-slate-300 bg-white p-5 dark:border-slate-700 dark:bg-slate-900"
            >
              <h2
                id="create-task-heading"
                className="text-lg font-bold text-slate-900 dark:text-slate-100"
              >
                Add a task
              </h2>
              <p className="mt-1 text-sm text-slate-700 dark:text-slate-300">
                Validated server-side with ASP.NET Core data annotations and strict JSON binding.
              </p>

              <form onSubmit={handleSubmit} noValidate className="mt-4 flex flex-col gap-4">
                {errors.form ? (
                  <div
                    role="alert"
                    className="rounded-lg border border-red-400 bg-red-50 px-3 py-2 text-sm font-medium text-red-900 dark:border-red-500 dark:bg-red-950 dark:text-red-100"
                  >
                    {errors.form}
                  </div>
                ) : null}

                {statusMessage ? (
                  <div
                    aria-live="polite"
                    className="rounded-lg border border-emerald-400 bg-emerald-50 px-3 py-2 text-sm font-medium text-emerald-900 dark:border-emerald-500 dark:bg-emerald-950 dark:text-emerald-100"
                  >
                    {statusMessage}
                  </div>
                ) : null}

                <div className="flex flex-col gap-1.5">
                  <label
                    htmlFor="task-title"
                    className="text-sm font-semibold text-slate-900 dark:text-slate-100"
                  >
                    Title <span className="text-red-700 dark:text-red-300">*</span>
                  </label>
                  <input
                    id="task-title"
                    name="title"
                    type="text"
                    required
                    maxLength={120}
                    value={title}
                    onChange={(event) => setTitle(event.target.value)}
                    aria-invalid={errors.title !== null}
                    aria-describedby={errors.title ? "task-title-error" : "task-title-hint"}
                    className="min-h-10 w-full rounded-lg border border-slate-400 bg-white px-3 py-2 text-sm text-slate-900 placeholder:text-slate-500 dark:border-slate-600 dark:bg-slate-950 dark:text-slate-100 dark:placeholder:text-slate-400"
                    placeholder="e.g., Write integration tests"
                  />
                  <p id="task-title-hint" className="text-xs text-slate-600 dark:text-slate-300">
                    Between 2 and 120 characters.
                  </p>
                  {errors.title ? (
                    <p
                      id="task-title-error"
                      role="alert"
                      className="text-sm font-medium text-red-800 dark:text-red-300"
                    >
                      {errors.title}
                    </p>
                  ) : null}
                </div>

                <div className="flex flex-col gap-1.5">
                  <label
                    htmlFor="task-notes"
                    className="text-sm font-semibold text-slate-900 dark:text-slate-100"
                  >
                    Notes
                  </label>
                  <textarea
                    id="task-notes"
                    name="notes"
                    rows={3}
                    maxLength={500}
                    value={notes}
                    onChange={(event) => setNotes(event.target.value)}
                    aria-invalid={errors.notes !== null}
                    aria-describedby={errors.notes ? "task-notes-error" : "task-notes-hint"}
                    className="w-full rounded-lg border border-slate-400 bg-white px-3 py-2 text-sm text-slate-900 placeholder:text-slate-500 dark:border-slate-600 dark:bg-slate-950 dark:text-slate-100 dark:placeholder:text-slate-400"
                    placeholder="Optional details (up to 500 characters)"
                  />
                  <p id="task-notes-hint" className="text-xs text-slate-600 dark:text-slate-300">
                    Optional, max 500 characters.
                  </p>
                  {errors.notes ? (
                    <p
                      id="task-notes-error"
                      role="alert"
                      className="text-sm font-medium text-red-800 dark:text-red-300"
                    >
                      {errors.notes}
                    </p>
                  ) : null}
                </div>

                <button
                  type="submit"
                  disabled={submitting}
                  className="inline-flex min-h-10 w-full items-center justify-center rounded-lg bg-blue-700 px-4 py-2 text-sm font-semibold text-white hover:bg-blue-800 disabled:cursor-not-allowed disabled:opacity-60 dark:bg-blue-400 dark:text-slate-950 dark:hover:bg-blue-300"
                >
                  {submitting ? "Saving…" : "Add task"}
                </button>
              </form>

              <div className="mt-6 border-t border-slate-200 pt-4 dark:border-slate-700">
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <h3 className="text-sm font-bold text-slate-900 dark:text-slate-100">
                    Optional tips
                  </h3>
                  <button
                    type="button"
                    onClick={handleLoadTips}
                    disabled={loadingTips}
                    className="inline-flex min-h-9 items-center justify-center rounded-md border border-slate-300 bg-slate-100 px-3 py-1.5 text-xs font-semibold text-slate-900 hover:bg-slate-200 disabled:cursor-not-allowed disabled:opacity-60 dark:border-slate-600 dark:bg-slate-800 dark:text-slate-100 dark:hover:bg-slate-700"
                  >
                    {loadingTips ? "Loading…" : tips ? "Reload tips" : "Load tips"}
                  </button>
                </div>
                {tips ? (
                  <ul className="mt-3 list-disc space-y-1.5 pl-5 text-sm text-slate-700 dark:text-slate-300">
                    {tips.map((tip) => (
                      <li key={tip} className="[overflow-wrap:anywhere]">
                        {tip}
                      </li>
                    ))}
                  </ul>
                ) : (
                  <p className="mt-2 text-xs text-slate-600 dark:text-slate-300">
                    Tips are marked optional and skipped until you request a partial reload.
                  </p>
                )}
              </div>
            </section>

            <section
              aria-labelledby="task-list-heading"
              className="overflow-hidden rounded-xl border border-slate-300 bg-white dark:border-slate-700 dark:bg-slate-900 lg:col-span-2"
            >
              <div className="flex flex-wrap items-center justify-between gap-2 border-b border-slate-300 px-5 py-4 dark:border-slate-700">
                <h2
                  id="task-list-heading"
                  className="text-lg font-bold text-slate-900 dark:text-slate-100"
                >
                  Task list
                </h2>
                <span className="text-sm font-medium text-slate-700 dark:text-slate-300">
                  {visibleTasks.length} shown
                </span>
              </div>

              <TaskPaginationToolbar query={query} onChange={handleQueryChange} />

              {visibleTasks.length === 0 ? (
                <p className="p-5 text-sm text-slate-700 dark:text-slate-300">
                  No tasks match this page. Adjust pagination or add a new task.
                </p>
              ) : (
                <section className="w-full overflow-x-auto" aria-labelledby="task-list-heading">
                  <table className="w-full min-w-[34rem] border-collapse text-left text-sm">
                    <thead className="bg-slate-100 text-xs font-bold uppercase tracking-wider text-slate-700 dark:bg-slate-800 dark:text-slate-300">
                      <tr>
                        <th scope="col" className="px-4 py-3">
                          ID
                        </th>
                        <th scope="col" className="px-4 py-3">
                          Title
                        </th>
                        <th scope="col" className="px-4 py-3">
                          Status
                        </th>
                        <th scope="col" className="px-4 py-3">
                          Created (UTC)
                        </th>
                      </tr>
                    </thead>
                    <tbody className="divide-y divide-slate-200 dark:divide-slate-700">
                      {visibleTasks.map((task) => (
                        <tr key={task.id} className="align-top">
                          <td className="px-4 py-3 font-medium tabular-nums text-slate-800 dark:text-slate-200">
                            {task.id}
                          </td>
                          <td className="max-w-md px-4 py-3 [overflow-wrap:anywhere]">
                            <p className="font-semibold text-slate-900 dark:text-slate-100">
                              {task.title}
                            </p>
                            {task.notes ? (
                              <p className="mt-1 text-slate-700 dark:text-slate-300">
                                {task.notes}
                              </p>
                            ) : null}
                          </td>
                          <td className="px-4 py-3">
                            {task.done ? (
                              <span className="inline-block rounded-full bg-emerald-100 px-2.5 py-0.5 text-xs font-bold text-emerald-900 dark:bg-emerald-950 dark:text-emerald-200">
                                Done
                              </span>
                            ) : (
                              <span className="inline-block rounded-full bg-amber-100 px-2.5 py-0.5 text-xs font-bold text-amber-900 dark:bg-amber-950 dark:text-amber-200">
                                Pending
                              </span>
                            )}
                          </td>
                          <td className="whitespace-nowrap px-4 py-3 tabular-nums text-slate-700 dark:text-slate-300">
                            {formatUtcTimestamp(task.createdAt)}
                          </td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </section>
              )}

              {query.mode === "cursor" && cursorTasks ? (
                <CursorPaginationControls page={cursorTasks} query={query} />
              ) : tasks ? (
                <OffsetPaginationControls page={tasks} query={query} />
              ) : null}
            </section>
          </div>
        </main>

        <footer className="border-t border-slate-300 bg-white text-sm text-slate-700 dark:border-slate-700 dark:bg-slate-900 dark:text-slate-300">
          <div className="mx-auto flex w-full max-w-6xl flex-wrap items-center justify-between gap-3 px-4 py-4 md:px-6">
            <span>{appName} · Inertia v3 Tasks</span>
            <a
              href="/ssr"
              className="font-medium text-blue-700 underline underline-offset-2 dark:text-blue-300"
            >
              Compare with Blazor SSR
            </a>
          </div>
        </footer>
      </div>
    </>
  );
}
