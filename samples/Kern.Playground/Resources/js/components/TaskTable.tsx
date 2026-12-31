import type { TaskCapabilities, TaskItem } from "../types/kern.generated";

interface TaskTableProps {
  readonly tasks: readonly TaskItem[];
  readonly taskCan: Readonly<Record<string, TaskCapabilities>>;
  readonly busyTaskId: number | null;
  readonly onToggleDone: (task: TaskItem) => void;
  readonly onDelete: (task: TaskItem) => void;
}

function formatUtcTimestamp(iso: string): string {
  const parsed = new Date(iso);
  if (Number.isNaN(parsed.getTime())) {
    return iso;
  }
  return parsed.toISOString().slice(0, 16).replace("T", " ");
}

export function TaskTable({ tasks, taskCan, busyTaskId, onToggleDone, onDelete }: TaskTableProps) {
  if (tasks.length === 0) {
    return (
      <p className="p-5 text-sm text-slate-700 dark:text-slate-300">
        No tasks match this page. Adjust pagination or add a new task.
      </p>
    );
  }

  return (
    <section className="w-full overflow-x-auto" aria-labelledby="task-list-heading">
      <table className="w-full min-w-[38rem] border-collapse text-left text-sm">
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
            <th scope="col" className="px-4 py-3 text-right">
              Actions
            </th>
          </tr>
        </thead>
        <tbody className="divide-y divide-slate-200 dark:divide-slate-700">
          {tasks.map((task) => {
            const can = taskCan[String(task.id)] ?? { edit: false, delete: false };
            const isBusy = busyTaskId === task.id;
            return (
              <tr key={task.id} className="align-top">
                <td className="px-4 py-3 font-medium tabular-nums text-slate-800 dark:text-slate-200">
                  {task.id}
                </td>
                <td className="max-w-md px-4 py-3 [overflow-wrap:anywhere]">
                  <p className="font-semibold text-slate-900 dark:text-slate-100">{task.title}</p>
                  {task.notes ? (
                    <p className="mt-1 text-slate-700 dark:text-slate-300">{task.notes}</p>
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
                <td className="whitespace-nowrap px-4 py-3 text-right">
                  {can.edit || can.delete ? (
                    <div className="inline-flex flex-wrap items-center justify-end gap-2">
                      {can.edit ? (
                        <button
                          type="button"
                          disabled={isBusy}
                          onClick={() => onToggleDone(task)}
                          aria-label={
                            task.done ? `Mark task ${task.id} pending` : `Mark task ${task.id} done`
                          }
                          className="inline-flex min-h-8 items-center rounded-md border border-slate-300 bg-white px-2.5 py-1 text-xs font-semibold text-slate-900 hover:bg-slate-100 disabled:cursor-not-allowed disabled:opacity-60 dark:border-slate-600 dark:bg-slate-800 dark:text-slate-100 dark:hover:bg-slate-700"
                        >
                          {task.done ? "Reopen" : "Complete"}
                        </button>
                      ) : null}
                      {can.delete ? (
                        <button
                          type="button"
                          disabled={isBusy}
                          onClick={() => onDelete(task)}
                          aria-label={`Delete task ${task.id}`}
                          className="inline-flex min-h-8 items-center rounded-md border border-red-300 bg-red-50 px-2.5 py-1 text-xs font-semibold text-red-900 hover:bg-red-100 disabled:cursor-not-allowed disabled:opacity-60 dark:border-red-700 dark:bg-red-950 dark:text-red-200 dark:hover:bg-red-900"
                        >
                          Delete
                        </button>
                      ) : null}
                    </div>
                  ) : (
                    <span className="text-xs font-medium text-slate-600 dark:text-slate-400">
                      Read-only
                    </span>
                  )}
                </td>
              </tr>
            );
          })}
        </tbody>
      </table>
    </section>
  );
}
