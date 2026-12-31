import { Link, router } from "@inertiajs/react";
import { type FormEvent, useState } from "react";
import type {
  Paginated,
  SearchHeadlineSegment,
  SearchHit,
  TaskItem,
} from "../types/kern.generated";

interface TaskSearchBarProps {
  readonly activeQuery: string | null;
  readonly perPage: number;
}

export function TaskSearchBar({ activeQuery, perPage }: TaskSearchBarProps) {
  const [input, setInput] = useState(activeQuery ?? "");

  function handleSubmit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    const trimmed = input.trim();
    if (trimmed.length === 0) {
      router.get("/tasks", { perPage: String(perPage) });
      return;
    }

    router.get("/tasks", { q: trimmed, perPage: String(perPage) });
  }

  function handleClear() {
    setInput("");
    router.get("/tasks", { perPage: String(perPage) });
  }

  return (
    <search aria-label="Search tasks">
      <form
        onSubmit={handleSubmit}
        className="flex flex-wrap items-end gap-2.5 border-b border-slate-300 bg-white px-5 py-3 dark:border-slate-700 dark:bg-slate-900"
      >
        <label className="flex min-w-0 flex-1 basis-56 flex-col gap-1 text-xs font-semibold text-slate-700 dark:text-slate-300">
          Search
          <input
            type="search"
            name="q"
            value={input}
            maxLength={200}
            onChange={(event) => setInput(event.target.value)}
            placeholder='Search title or notes ("phrase", OR, -exclude)'
            className="min-h-10 w-full rounded-lg border border-slate-400 bg-white px-3 py-1.5 text-sm text-slate-900 placeholder:text-slate-500 dark:border-slate-600 dark:bg-slate-950 dark:text-slate-100 dark:placeholder:text-slate-400"
          />
        </label>

        <button
          type="submit"
          className="inline-flex min-h-10 items-center justify-center rounded-lg bg-blue-700 px-4 py-1.5 text-sm font-semibold text-white hover:bg-blue-800 dark:bg-blue-400 dark:text-slate-950 dark:hover:bg-blue-300"
        >
          Search
        </button>

        {activeQuery ? (
          <button
            type="button"
            onClick={handleClear}
            className="inline-flex min-h-10 items-center justify-center rounded-lg border border-slate-300 bg-slate-100 px-3.5 py-1.5 text-sm font-semibold text-slate-900 hover:bg-slate-200 dark:border-slate-600 dark:bg-slate-800 dark:text-slate-100 dark:hover:bg-slate-700"
          >
            Clear
          </button>
        ) : null}
      </form>
    </search>
  );
}

function SafeHeadline({ segments }: { readonly segments: readonly SearchHeadlineSegment[] }) {
  return (
    <>
      {segments.map((segment, index) =>
        segment.isMatch ? (
          <mark
            // biome-ignore lint/suspicious/noArrayIndexKey: ordered immutable headline fragments
            key={`${index}-${segment.text}`}
            className="rounded bg-amber-200 px-0.5 font-semibold text-slate-950 dark:bg-amber-400 dark:text-slate-950"
          >
            {segment.text}
          </mark>
        ) : (
          <span
            // biome-ignore lint/suspicious/noArrayIndexKey: ordered immutable headline fragments
            key={`${index}-${segment.text}`}
          >
            {segment.text}
          </span>
        ),
      )}
    </>
  );
}

function buildSearchPageUrl(query: string, page: number, perPage: number): string {
  const params = new URLSearchParams({
    q: query,
    page: String(page),
    perPage: String(perPage),
  });
  return `/tasks?${params.toString()}`;
}

interface TaskSearchResultsProps {
  readonly query: string;
  readonly results: Paginated<SearchHit<TaskItem>>;
}

export function TaskSearchResults({ query, results }: TaskSearchResultsProps) {
  const safeTotalPages = Math.max(1, results.totalPages);
  const noun = results.total === 1 ? "match" : "matches";

  if (results.items.length === 0) {
    return (
      <p className="p-5 text-sm text-slate-700 dark:text-slate-300">
        No tasks matched &ldquo;{query}&rdquo;. Try fewer words or clear the search.
      </p>
    );
  }

  return (
    <>
      <section className="w-full overflow-x-auto" aria-label="Task search results">
        <table className="w-full min-w-[34rem] border-collapse text-left text-sm">
          <thead className="bg-slate-100 text-xs font-bold uppercase tracking-wider text-slate-700 dark:bg-slate-800 dark:text-slate-300">
            <tr>
              <th scope="col" className="px-4 py-3">
                ID
              </th>
              <th scope="col" className="px-4 py-3">
                Match
              </th>
              <th scope="col" className="px-4 py-3 text-right">
                Rank
              </th>
              <th scope="col" className="px-4 py-3">
                Status
              </th>
            </tr>
          </thead>
          <tbody className="divide-y divide-slate-200 dark:divide-slate-700">
            {results.items.map((hit) => (
              <tr key={hit.item.id} className="align-top">
                <td className="px-4 py-3 font-medium tabular-nums text-slate-800 dark:text-slate-200">
                  {hit.item.id}
                </td>
                <td className="max-w-md px-4 py-3 [overflow-wrap:anywhere]">
                  <p className="font-semibold text-slate-900 dark:text-slate-100">
                    {hit.item.title}
                  </p>
                  <p className="mt-1 text-slate-700 dark:text-slate-300">
                    <SafeHeadline segments={hit.headline} />
                  </p>
                </td>
                <td className="whitespace-nowrap px-4 py-3 text-right tabular-nums text-slate-700 dark:text-slate-300">
                  {hit.rank.toFixed(3)}
                </td>
                <td className="px-4 py-3">
                  {hit.item.done ? (
                    <span className="inline-block rounded-full bg-emerald-100 px-2.5 py-0.5 text-xs font-bold text-emerald-900 dark:bg-emerald-950 dark:text-emerald-200">
                      Done
                    </span>
                  ) : (
                    <span className="inline-block rounded-full bg-amber-100 px-2.5 py-0.5 text-xs font-bold text-amber-900 dark:bg-amber-950 dark:text-amber-200">
                      Pending
                    </span>
                  )}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      </section>

      <nav
        aria-label="Search results pagination"
        className="flex flex-wrap items-center justify-between gap-3 border-t border-slate-300 bg-white px-5 py-3.5 dark:border-slate-700 dark:bg-slate-900"
      >
        <p aria-live="polite" className="text-sm tabular-nums text-slate-700 dark:text-slate-300">
          {`Page ${results.page} of ${safeTotalPages} · ${results.total} ${noun}`}
        </p>

        {results.hasPrevious || results.hasNext ? (
          <ul className="flex flex-wrap items-center gap-1.5">
            <li>
              {results.hasPrevious ? (
                <Link
                  href={buildSearchPageUrl(query, results.page - 1, results.perPage)}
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
              {results.hasNext ? (
                <Link
                  href={buildSearchPageUrl(query, results.page + 1, results.perPage)}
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
    </>
  );
}
