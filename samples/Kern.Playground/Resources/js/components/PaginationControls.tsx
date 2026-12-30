import { Link } from "@inertiajs/react";
import type { CursorPage, Paginated, TaskListQueryProps } from "../types/kern.generated";

const PER_PAGE_OPTIONS = [2, 5, 10, 20] as const;

interface TaskPaginationToolbarProps {
  readonly query: TaskListQueryProps;
  readonly onChange: (next: Partial<TaskListQueryProps>) => void;
}

export function TaskPaginationToolbar({ query, onChange }: TaskPaginationToolbarProps) {
  return (
    <div className="flex flex-wrap items-end justify-between gap-3 border-b border-slate-300 bg-white px-5 py-3 dark:border-slate-700 dark:bg-slate-900">
      <fieldset
        aria-label="Pagination mode"
        className="inline-flex items-center gap-1 rounded-lg border border-slate-300 bg-slate-100 p-1 dark:border-slate-700 dark:bg-slate-800"
      >
        <button
          type="button"
          onClick={() => onChange({ mode: "offset" })}
          aria-pressed={query.mode === "offset"}
          className={
            query.mode === "offset"
              ? "min-h-10 min-w-16 rounded-md bg-blue-700 px-3 py-1.5 text-sm font-semibold text-white dark:bg-blue-400 dark:text-slate-950"
              : "min-h-10 min-w-16 rounded-md px-3 py-1.5 text-sm font-semibold text-slate-800 hover:bg-white dark:text-slate-200 dark:hover:bg-slate-700"
          }
        >
          Offset
        </button>
        <button
          type="button"
          onClick={() => onChange({ mode: "cursor" })}
          aria-pressed={query.mode === "cursor"}
          className={
            query.mode === "cursor"
              ? "min-h-10 min-w-16 rounded-md bg-blue-700 px-3 py-1.5 text-sm font-semibold text-white dark:bg-blue-400 dark:text-slate-950"
              : "min-h-10 min-w-16 rounded-md px-3 py-1.5 text-sm font-semibold text-slate-800 hover:bg-white dark:text-slate-200 dark:hover:bg-slate-700"
          }
        >
          Cursor
        </button>
      </fieldset>

      <div className="flex flex-wrap items-end gap-3">
        <label className="flex flex-col gap-1 text-xs font-semibold text-slate-700 dark:text-slate-300">
          Sort
          <select
            value={query.sort}
            onChange={(event) => onChange({ sort: event.target.value })}
            className="min-h-10 rounded-lg border border-slate-400 bg-white px-2.5 py-1.5 text-sm text-slate-900 dark:border-slate-600 dark:bg-slate-950 dark:text-slate-100"
          >
            <option value="id">ID</option>
            <option value="title">Title</option>
            <option value="createdAt">Created</option>
            <option value="done">Status</option>
          </select>
        </label>

        <label className="flex flex-col gap-1 text-xs font-semibold text-slate-700 dark:text-slate-300">
          Order
          <select
            value={query.dir}
            onChange={(event) => onChange({ dir: event.target.value })}
            className="min-h-10 rounded-lg border border-slate-400 bg-white px-2.5 py-1.5 text-sm text-slate-900 dark:border-slate-600 dark:bg-slate-950 dark:text-slate-100"
          >
            <option value="asc">Ascending</option>
            <option value="desc">Descending</option>
          </select>
        </label>

        <label className="flex flex-col gap-1 text-xs font-semibold text-slate-700 dark:text-slate-300">
          Per page
          <select
            value={query.perPage}
            onChange={(event) => onChange({ perPage: Number(event.target.value) })}
            className="min-h-10 rounded-lg border border-slate-400 bg-white px-2.5 py-1.5 text-sm text-slate-900 dark:border-slate-600 dark:bg-slate-950 dark:text-slate-100"
          >
            {PER_PAGE_OPTIONS.map((option) => (
              <option key={option} value={option}>
                {option}
              </option>
            ))}
          </select>
        </label>
      </div>
    </div>
  );
}

function buildOffsetUrl(query: TaskListQueryProps, page: number): string {
  const params = new URLSearchParams({
    mode: "offset",
    page: String(page),
    perPage: String(query.perPage),
    sort: query.sort,
    dir: query.dir,
  });
  return `/tasks?${params.toString()}`;
}

function buildCursorUrl(query: TaskListQueryProps, cursor: string): string {
  const params = new URLSearchParams({
    mode: "cursor",
    cursor,
    perPage: String(query.perPage),
    sort: query.sort,
    dir: query.dir,
  });
  return `/tasks?${params.toString()}`;
}

function buildPageNumbers(current: number, totalPages: number): readonly (number | null)[] {
  const pages = new Set<number>([1, totalPages]);
  for (let p = Math.max(1, current - 2); p <= Math.min(totalPages, current + 2); p += 1) {
    pages.add(p);
  }
  const sorted = [...pages].sort((a, b) => a - b);
  const tokens: (number | null)[] = [];
  let prev: number | null = null;
  for (const page of sorted) {
    if (prev !== null && page - prev > 1) {
      tokens.push(page - prev === 2 ? prev + 1 : null);
    }
    tokens.push(page);
    prev = page;
  }
  return tokens;
}

interface OffsetPaginationControlsProps<T> {
  readonly page: Paginated<T>;
  readonly query: TaskListQueryProps;
}

export function OffsetPaginationControls<T>({ page, query }: OffsetPaginationControlsProps<T>) {
  const safeTotalPages = Math.max(1, page.totalPages);
  const tokens = page.totalPages > 1 ? buildPageNumbers(page.page, page.totalPages) : [];
  const noun = page.total === 1 ? "task" : "tasks";

  return (
    <nav
      aria-label="Tasks pagination"
      className="flex flex-wrap items-center justify-between gap-3 border-t border-slate-300 bg-white px-5 py-3.5 dark:border-slate-700 dark:bg-slate-900"
    >
      <p aria-live="polite" className="text-sm tabular-nums text-slate-700 dark:text-slate-300">
        {page.total === 0
          ? "0 tasks"
          : `Page ${page.page} of ${safeTotalPages} · ${page.total} ${noun}`}
      </p>

      {page.totalPages > 1 || page.hasPrevious || page.hasNext ? (
        <ul className="flex flex-wrap items-center gap-1.5">
          <li>
            {page.hasPrevious ? (
              <Link
                href={buildOffsetUrl(query, Math.min(page.page - 1, Math.max(1, page.totalPages)))}
                rel="prev"
                className="inline-flex min-h-10 min-w-10 items-center justify-center rounded-lg border border-slate-300 bg-white px-3.5 py-1.5 text-sm font-semibold text-slate-900 hover:bg-slate-100 dark:border-slate-600 dark:bg-slate-900 dark:text-slate-100 dark:hover:bg-slate-800"
              >
                Previous
              </Link>
            ) : (
              <span
                aria-disabled="true"
                className="inline-flex min-h-10 min-w-10 cursor-not-allowed items-center justify-center rounded-lg border border-slate-300 bg-slate-100 px-3.5 py-1.5 text-sm font-semibold text-slate-600 dark:border-slate-700 dark:bg-slate-800 dark:text-slate-400"
              >
                Previous
              </span>
            )}
          </li>

          {tokens.map((token, idx) =>
            token === null ? (
              // biome-ignore lint/suspicious/noArrayIndexKey: static ellipsis separator position
              <li key={`ellipsis-${idx}`}>
                <span
                  aria-hidden="true"
                  className="inline-flex min-h-10 min-w-6 items-center justify-center font-semibold text-slate-600 dark:text-slate-400"
                >
                  …
                </span>
              </li>
            ) : (
              <li key={token}>
                <Link
                  href={buildOffsetUrl(query, token)}
                  aria-current={token === page.page ? "page" : undefined}
                  aria-label={
                    token === page.page ? `Page ${token}, current page` : `Go to page ${token}`
                  }
                  className={
                    token === page.page
                      ? "inline-flex min-h-10 min-w-10 items-center justify-center rounded-lg border border-blue-700 bg-blue-700 px-2.5 py-1.5 text-sm font-semibold tabular-nums text-white hover:bg-blue-800 dark:border-blue-400 dark:bg-blue-400 dark:text-slate-950 dark:hover:bg-blue-300"
                      : "inline-flex min-h-10 min-w-10 items-center justify-center rounded-lg border border-slate-300 bg-white px-2.5 py-1.5 text-sm font-semibold tabular-nums text-slate-900 hover:bg-slate-100 dark:border-slate-600 dark:bg-slate-900 dark:text-slate-100 dark:hover:bg-slate-800"
                  }
                >
                  {token}
                </Link>
              </li>
            ),
          )}

          <li>
            {page.hasNext ? (
              <Link
                href={buildOffsetUrl(query, page.page + 1)}
                rel="next"
                className="inline-flex min-h-10 min-w-10 items-center justify-center rounded-lg border border-slate-300 bg-white px-3.5 py-1.5 text-sm font-semibold text-slate-900 hover:bg-slate-100 dark:border-slate-600 dark:bg-slate-900 dark:text-slate-100 dark:hover:bg-slate-800"
              >
                Next
              </Link>
            ) : (
              <span
                aria-disabled="true"
                className="inline-flex min-h-10 min-w-10 cursor-not-allowed items-center justify-center rounded-lg border border-slate-300 bg-slate-100 px-3.5 py-1.5 text-sm font-semibold text-slate-600 dark:border-slate-700 dark:bg-slate-800 dark:text-slate-400"
              >
                Next
              </span>
            )}
          </li>
        </ul>
      ) : null}
    </nav>
  );
}

interface CursorPaginationControlsProps<T> {
  readonly page: CursorPage<T>;
  readonly query: TaskListQueryProps;
}

export function CursorPaginationControls<T>({ page, query }: CursorPaginationControlsProps<T>) {
  const noun = page.items.length === 1 ? "task" : "tasks";

  return (
    <nav
      aria-label="Tasks pagination"
      className="flex flex-wrap items-center justify-between gap-3 border-t border-slate-300 bg-white px-5 py-3.5 dark:border-slate-700 dark:bg-slate-900"
    >
      <p aria-live="polite" className="text-sm tabular-nums text-slate-700 dark:text-slate-300">
        {page.items.length > 0
          ? `Showing ${page.items.length} ${noun} (cursor mode)`
          : "No items on this cursor page"}
      </p>

      {page.prevCursor || (page.hasMore && page.nextCursor) ? (
        <ul className="flex flex-wrap items-center gap-1.5">
          <li>
            {page.prevCursor ? (
              <Link
                href={buildCursorUrl(query, page.prevCursor)}
                rel="prev"
                className="inline-flex min-h-10 min-w-10 items-center justify-center rounded-lg border border-slate-300 bg-white px-3.5 py-1.5 text-sm font-semibold text-slate-900 hover:bg-slate-100 dark:border-slate-600 dark:bg-slate-900 dark:text-slate-100 dark:hover:bg-slate-800"
              >
                Previous
              </Link>
            ) : (
              <span
                aria-disabled="true"
                className="inline-flex min-h-10 min-w-10 cursor-not-allowed items-center justify-center rounded-lg border border-slate-300 bg-slate-100 px-3.5 py-1.5 text-sm font-semibold text-slate-600 dark:border-slate-700 dark:bg-slate-800 dark:text-slate-400"
              >
                Previous
              </span>
            )}
          </li>
          <li>
            {page.hasMore && page.nextCursor ? (
              <Link
                href={buildCursorUrl(query, page.nextCursor)}
                rel="next"
                className="inline-flex min-h-10 min-w-10 items-center justify-center rounded-lg border border-slate-300 bg-white px-3.5 py-1.5 text-sm font-semibold text-slate-900 hover:bg-slate-100 dark:border-slate-600 dark:bg-slate-900 dark:text-slate-100 dark:hover:bg-slate-800"
              >
                Next
              </Link>
            ) : (
              <span
                aria-disabled="true"
                className="inline-flex min-h-10 min-w-10 cursor-not-allowed items-center justify-center rounded-lg border border-slate-300 bg-slate-100 px-3.5 py-1.5 text-sm font-semibold text-slate-600 dark:border-slate-700 dark:bg-slate-800 dark:text-slate-400"
              >
                Next
              </span>
            )}
          </li>
        </ul>
      ) : null}
    </nav>
  );
}
