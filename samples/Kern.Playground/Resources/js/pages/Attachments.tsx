import { Head, Link, router, useForm, usePage } from "@inertiajs/react";
import { type FormEvent, useRef, useState } from "react";
import {
  extractProblemMessage,
  formatBytes,
  formatUtcTimestamp,
  parsePresignResponse,
} from "../lib/attachmentHelpers";
import type { AttachmentsPageProps as GeneratedAttachmentsPageProps } from "../types/kern.generated";

interface AttachmentsPageProps extends GeneratedAttachmentsPageProps {
  [key: string]: unknown;
}

export default function Attachments() {
  const { props } = usePage<AttachmentsPageProps>();
  const { appName, selectedTaskId, tasks, attachments, maxUploadBytes, allowedExtensions } = props;
  const defaultTaskId = selectedTaskId ?? tasks[0]?.id ?? 0;

  const proxiedInputRef = useRef<HTMLInputElement | null>(null);
  const directInputRef = useRef<HTMLInputElement | null>(null);

  const form = useForm<{ taskId: string; file: File | null }>({
    taskId: defaultTaskId > 0 ? String(defaultTaskId) : "",
    file: null,
  });

  const [proxiedSuccess, setProxiedSuccess] = useState<string | null>(null);
  const [directTaskId, setDirectTaskId] = useState<string>(
    defaultTaskId > 0 ? String(defaultTaskId) : "",
  );
  const [directFile, setDirectFile] = useState<File | null>(null);
  const [directProgress, setDirectProgress] = useState<number | null>(null);
  const [directBusy, setDirectBusy] = useState(false);
  const [directError, setDirectError] = useState<string | null>(null);
  const [directSuccess, setDirectSuccess] = useState<string | null>(null);

  const acceptList = allowedExtensions.join(",");

  function handleProxiedSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (form.processing) {
      return;
    }

    setProxiedSuccess(null);
    form.clearErrors();
    form.post("/attachments", {
      forceFormData: true,
      preserveScroll: true,
      onSuccess() {
        setProxiedSuccess("Attachment uploaded through Inertia useForm.");
        form.setData("file", null);
        if (proxiedInputRef.current) {
          proxiedInputRef.current.value = "";
        }
      },
    });
  }

  async function handleDirectSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (directBusy) {
      return;
    }

    setDirectError(null);
    setDirectSuccess(null);

    if (!directFile) {
      setDirectError("Choose a file before starting a direct upload.");
      return;
    }

    const numericTaskId = Number.parseInt(directTaskId, 10);
    if (!Number.isFinite(numericTaskId) || numericTaskId <= 0) {
      setDirectError("Select a valid task.");
      return;
    }

    setDirectBusy(true);
    setDirectProgress(10);

    try {
      const contentType =
        directFile.type.trim().length > 0 ? directFile.type : "application/octet-stream";

      const presignResponse = await fetch("/api/attachments/presign", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          taskId: numericTaskId,
          fileName: directFile.name,
          contentType,
          size: directFile.size,
        }),
      });

      if (!presignResponse.ok) {
        const body: unknown = await presignResponse.json().catch(() => null);
        setDirectError(
          extractProblemMessage(body, `Presign failed with HTTP ${presignResponse.status}.`),
        );
        return;
      }

      const presigned = parsePresignResponse(await presignResponse.json());
      if (!presigned) {
        setDirectError("Server returned an unexpected presign response.");
        return;
      }

      setDirectProgress(45);

      const putResponse = await fetch(presigned.uploadUrl, {
        method: presigned.method,
        headers: { "Content-Type": presigned.contentType },
        body: directFile,
      });

      if (!putResponse.ok) {
        const body: unknown = await putResponse.json().catch(() => null);
        setDirectError(
          extractProblemMessage(body, `Direct upload failed with HTTP ${putResponse.status}.`),
        );
        return;
      }

      setDirectProgress(80);

      const confirmResponse = await fetch("/api/attachments/confirm", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          uploadId: presigned.uploadId,
          taskId: numericTaskId,
        }),
      });

      if (!confirmResponse.ok) {
        const body: unknown = await confirmResponse.json().catch(() => null);
        setDirectError(
          extractProblemMessage(body, `Confirmation failed with HTTP ${confirmResponse.status}.`),
        );
        return;
      }

      setDirectProgress(100);
      setDirectFile(null);
      if (directInputRef.current) {
        directInputRef.current.value = "";
      }
      setDirectSuccess("Direct presigned upload completed and verified.");
      router.reload({ only: ["attachments"] });
    } catch {
      setDirectError("Network error while uploading attachment. Please try again.");
    } finally {
      setDirectBusy(false);
    }
  }

  return (
    <>
      <Head title={`${appName} — Attachments`} />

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
                className="inline-flex min-h-10 items-center rounded-md px-3 py-1.5 text-sm font-medium text-slate-800 hover:bg-slate-100 dark:text-slate-200 dark:hover:bg-slate-800"
              >
                Home
              </Link>
              <Link
                href="/tasks"
                className="inline-flex min-h-10 items-center rounded-md px-3 py-1.5 text-sm font-medium text-slate-800 hover:bg-slate-100 dark:text-slate-200 dark:hover:bg-slate-800"
              >
                Tasks
              </Link>
              <Link
                href="/attachments"
                aria-current="page"
                className="inline-flex min-h-10 items-center rounded-md bg-slate-100 px-3 py-1.5 text-sm font-bold text-blue-700 dark:bg-slate-800 dark:text-blue-300"
              >
                Attachments
              </Link>
              <a
                href="/ssr/attachments"
                className="inline-flex min-h-10 items-center rounded-md px-3 py-1.5 text-sm font-medium text-slate-800 hover:bg-slate-100 dark:text-slate-200 dark:hover:bg-slate-800"
              >
                SSR Uploads
              </a>
            </nav>
          </div>
        </header>

        <main
          id="main-content"
          className="mx-auto flex w-full max-w-6xl flex-1 flex-col gap-6 px-4 py-6 md:px-6 md:py-8"
        >
          <section aria-labelledby="attachments-title" className="flex flex-col gap-2">
            <p className="text-xs font-bold uppercase tracking-wider text-blue-700 dark:text-blue-300">
              Kern.Storage · Inertia useForm · Presigned Direct Uploads
            </p>
            <h1
              id="attachments-title"
              className="text-2xl font-bold leading-tight text-slate-900 dark:text-slate-100 md:text-3xl"
            >
              Task attachments
            </h1>
            <p className="max-w-3xl text-sm text-slate-700 [overflow-wrap:anywhere] dark:text-slate-300">
              Allowed formats: {allowedExtensions.join(", ")} · Max {formatBytes(maxUploadBytes)}.
              Every upload checks extension, MIME type, magic bytes, and rejects unknown form
              fields.
            </p>
          </section>

          <div className="grid gap-6 lg:grid-cols-2">
            <section
              aria-labelledby="proxied-heading"
              className="rounded-xl border border-slate-300 bg-white p-5 dark:border-slate-700 dark:bg-slate-900"
            >
              <h2
                id="proxied-heading"
                className="text-lg font-bold text-slate-900 dark:text-slate-100"
              >
                Proxied upload (Inertia useForm)
              </h2>
              <p className="mt-1 text-sm text-slate-700 dark:text-slate-300">
                Posts multipart/form-data through ASP.NET Core with progress tracking.
              </p>

              <form onSubmit={handleProxiedSubmit} noValidate className="mt-4 flex flex-col gap-4">
                {proxiedSuccess ? (
                  <p
                    role="status"
                    aria-live="polite"
                    className="rounded-lg border border-emerald-400 bg-emerald-50 px-3 py-2 text-sm font-medium text-emerald-900 dark:border-emerald-500 dark:bg-emerald-950 dark:text-emerald-100"
                  >
                    {proxiedSuccess}
                  </p>
                ) : null}

                {Object.keys(form.errors).length > 0 ? (
                  <div
                    role="alert"
                    className="rounded-lg border border-red-400 bg-red-50 px-3 py-2 text-sm font-medium text-red-900 dark:border-red-500 dark:bg-red-950 dark:text-red-100"
                  >
                    {Object.entries(form.errors).map(([field, message]) => (
                      <p key={field}>
                        <strong>{field}:</strong> {message}
                      </p>
                    ))}
                  </div>
                ) : null}

                <div className="flex flex-col gap-1.5">
                  <label
                    htmlFor="proxied-task-id"
                    className="text-sm font-semibold text-slate-900 dark:text-slate-100"
                  >
                    Task
                  </label>
                  <select
                    id="proxied-task-id"
                    name="taskId"
                    value={form.data.taskId}
                    onChange={(event) => form.setData("taskId", event.target.value)}
                    className="min-h-10 w-full rounded-lg border border-slate-400 bg-white px-3 py-2 text-sm text-slate-900 dark:border-slate-600 dark:bg-slate-950 dark:text-slate-100"
                  >
                    {tasks.map((task) => (
                      <option key={task.id} value={String(task.id)}>
                        #{task.id} — {task.title}
                      </option>
                    ))}
                  </select>
                </div>

                <div className="flex flex-col gap-1.5">
                  <label
                    htmlFor="proxied-file"
                    className="text-sm font-semibold text-slate-900 dark:text-slate-100"
                  >
                    File
                  </label>
                  <input
                    ref={proxiedInputRef}
                    id="proxied-file"
                    name="file"
                    type="file"
                    accept={acceptList}
                    onChange={(event) => form.setData("file", event.target.files?.[0] ?? null)}
                    className="min-h-10 w-full rounded-lg border border-slate-400 bg-slate-50 px-3 py-2 text-sm text-slate-900 dark:border-slate-600 dark:bg-slate-950 dark:text-slate-100"
                  />
                </div>

                {form.progress ? (
                  <div className="flex flex-col gap-1">
                    <span className="text-xs font-semibold text-slate-700 dark:text-slate-300">
                      Uploading… {form.progress.percentage ?? 0}%
                    </span>
                    <progress
                      max={100}
                      value={form.progress.percentage ?? 0}
                      className="h-2 w-full accent-blue-700 dark:accent-blue-400"
                    />
                  </div>
                ) : null}

                <button
                  type="submit"
                  disabled={form.processing}
                  className="inline-flex min-h-10 w-full items-center justify-center rounded-lg bg-blue-700 px-4 py-2 text-sm font-semibold text-white hover:bg-blue-800 disabled:cursor-not-allowed disabled:opacity-60 dark:bg-blue-400 dark:text-slate-950 dark:hover:bg-blue-300"
                >
                  {form.processing ? "Uploading…" : "Upload via Inertia"}
                </button>
              </form>
            </section>

            <section
              aria-labelledby="direct-heading"
              className="rounded-xl border border-slate-300 bg-white p-5 dark:border-slate-700 dark:bg-slate-900"
            >
              <h2
                id="direct-heading"
                className="text-lg font-bold text-slate-900 dark:text-slate-100"
              >
                Direct upload (presign + PUT + confirm)
              </h2>
              <p className="mt-1 text-sm text-slate-700 dark:text-slate-300">
                Requests a signed upload URL, uploads bytes directly, then confirms size, MIME, and
                magic bytes.
              </p>

              <form onSubmit={handleDirectSubmit} noValidate className="mt-4 flex flex-col gap-4">
                {directSuccess ? (
                  <p
                    role="status"
                    aria-live="polite"
                    className="rounded-lg border border-emerald-400 bg-emerald-50 px-3 py-2 text-sm font-medium text-emerald-900 dark:border-emerald-500 dark:bg-emerald-950 dark:text-emerald-100"
                  >
                    {directSuccess}
                  </p>
                ) : null}

                {directError ? (
                  <p
                    role="alert"
                    className="rounded-lg border border-red-400 bg-red-50 px-3 py-2 text-sm font-medium text-red-900 dark:border-red-500 dark:bg-red-950 dark:text-red-100"
                  >
                    {directError}
                  </p>
                ) : null}

                <div className="flex flex-col gap-1.5">
                  <label
                    htmlFor="direct-task-id"
                    className="text-sm font-semibold text-slate-900 dark:text-slate-100"
                  >
                    Task
                  </label>
                  <select
                    id="direct-task-id"
                    name="directTaskId"
                    value={directTaskId}
                    onChange={(event) => setDirectTaskId(event.target.value)}
                    className="min-h-10 w-full rounded-lg border border-slate-400 bg-white px-3 py-2 text-sm text-slate-900 dark:border-slate-600 dark:bg-slate-950 dark:text-slate-100"
                  >
                    {tasks.map((task) => (
                      <option key={task.id} value={String(task.id)}>
                        #{task.id} — {task.title}
                      </option>
                    ))}
                  </select>
                </div>

                <div className="flex flex-col gap-1.5">
                  <label
                    htmlFor="direct-file"
                    className="text-sm font-semibold text-slate-900 dark:text-slate-100"
                  >
                    File
                  </label>
                  <input
                    ref={directInputRef}
                    id="direct-file"
                    name="directFile"
                    type="file"
                    accept={acceptList}
                    onChange={(event) => setDirectFile(event.target.files?.[0] ?? null)}
                    className="min-h-10 w-full rounded-lg border border-slate-400 bg-slate-50 px-3 py-2 text-sm text-slate-900 dark:border-slate-600 dark:bg-slate-950 dark:text-slate-100"
                  />
                </div>

                {directProgress !== null ? (
                  <div className="flex flex-col gap-1">
                    <span className="text-xs font-semibold text-slate-700 dark:text-slate-300">
                      Direct upload progress: {directProgress}%
                    </span>
                    <progress
                      max={100}
                      value={directProgress}
                      className="h-2 w-full accent-emerald-700 dark:accent-emerald-400"
                    />
                  </div>
                ) : null}

                <button
                  type="submit"
                  disabled={directBusy}
                  className="inline-flex min-h-10 w-full items-center justify-center rounded-lg border border-slate-400 bg-slate-100 px-4 py-2 text-sm font-semibold text-slate-900 hover:bg-slate-200 disabled:cursor-not-allowed disabled:opacity-60 dark:border-slate-600 dark:bg-slate-800 dark:text-slate-100 dark:hover:bg-slate-700"
                >
                  {directBusy ? "Uploading…" : "Presign & upload"}
                </button>
              </form>
            </section>
          </div>

          <section
            aria-labelledby="attachments-list-heading"
            className="overflow-hidden rounded-xl border border-slate-300 bg-white dark:border-slate-700 dark:bg-slate-900"
          >
            <div className="flex flex-wrap items-center justify-between gap-2 border-b border-slate-300 px-5 py-4 dark:border-slate-700">
              <h2
                id="attachments-list-heading"
                className="text-lg font-bold text-slate-900 dark:text-slate-100"
              >
                Uploaded attachments
              </h2>
              <span className="text-sm font-semibold text-slate-700 dark:text-slate-300">
                {attachments.length} stored
              </span>
            </div>

            {attachments.length === 0 ? (
              <p className="p-5 text-sm text-slate-700 dark:text-slate-300">
                No attachments uploaded yet. Try either the proxied or direct form above.
              </p>
            ) : (
              <div className="w-full overflow-x-auto">
                <table className="w-full min-w-[38rem] border-collapse text-left text-sm">
                  <thead className="bg-slate-100 text-xs font-bold uppercase tracking-wider text-slate-700 dark:bg-slate-800 dark:text-slate-300">
                    <tr>
                      <th scope="col" className="px-4 py-3">
                        Task
                      </th>
                      <th scope="col" className="px-4 py-3">
                        File
                      </th>
                      <th scope="col" className="px-4 py-3">
                        Type
                      </th>
                      <th scope="col" className="px-4 py-3">
                        Size
                      </th>
                      <th scope="col" className="px-4 py-3">
                        Mode
                      </th>
                      <th scope="col" className="px-4 py-3">
                        Uploaded (UTC)
                      </th>
                      <th scope="col" className="px-4 py-3">
                        Action
                      </th>
                    </tr>
                  </thead>
                  <tbody className="divide-y divide-slate-200 dark:divide-slate-700">
                    {attachments.map((item) => (
                      <tr key={item.id} className="align-top">
                        <td className="whitespace-nowrap px-4 py-3 font-medium tabular-nums">
                          #{item.taskId}
                        </td>
                        <td className="max-w-xs px-4 py-3 font-mono text-xs [overflow-wrap:anywhere]">
                          {item.fileName}
                        </td>
                        <td className="whitespace-nowrap px-4 py-3">{item.contentType}</td>
                        <td className="whitespace-nowrap px-4 py-3 tabular-nums">
                          {formatBytes(item.size)}
                        </td>
                        <td className="px-4 py-3">
                          <span
                            className={`inline-block rounded-full px-2.5 py-0.5 text-xs font-bold ${
                              item.uploadMode === "direct"
                                ? "bg-emerald-100 text-emerald-900 dark:bg-emerald-950 dark:text-emerald-200"
                                : "bg-blue-100 text-blue-900 dark:bg-blue-950 dark:text-blue-200"
                            }`}
                          >
                            {item.uploadMode}
                          </span>
                        </td>
                        <td className="whitespace-nowrap px-4 py-3 tabular-nums">
                          {formatUtcTimestamp(item.uploadedAt)}
                        </td>
                        <td className="whitespace-nowrap px-4 py-3">
                          <a
                            href={item.downloadPath}
                            className="inline-flex min-h-9 items-center rounded-md border border-slate-300 bg-slate-100 px-3 py-1 text-xs font-semibold text-slate-900 hover:bg-slate-200 dark:border-slate-600 dark:bg-slate-800 dark:text-slate-100 dark:hover:bg-slate-700"
                          >
                            Download
                          </a>
                        </td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}
          </section>
        </main>

        <footer className="border-t border-slate-300 bg-white text-sm text-slate-700 dark:border-slate-700 dark:bg-slate-900 dark:text-slate-300">
          <div className="mx-auto flex w-full max-w-6xl flex-wrap items-center justify-between gap-3 px-4 py-4 md:px-6">
            <span>{appName} · Task Attachments</span>
            <a
              href="/ssr/attachments"
              className="font-medium text-blue-700 underline underline-offset-2 dark:text-blue-300"
            >
              Compare with zero-JS Blazor SSR
            </a>
          </div>
        </footer>
      </div>
    </>
  );
}
