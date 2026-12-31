import { Link } from "@inertiajs/react";
import { NotificationBell } from "./NotificationBell";

interface TasksHeaderProps {
  readonly appName: string;
  readonly taskCount: number;
}

export function TasksHeader({ appName, taskCount }: TasksHeaderProps) {
  return (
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
          <NotificationBell />
        </nav>
      </div>
    </header>
  );
}
