import { Head, Link, usePage } from "@inertiajs/react";
import type {
  FeatureFlagsSharedProps,
  HomePageProps as GeneratedHomePageProps,
} from "../types/kern.generated";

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

interface HomePageProps extends GeneratedHomePageProps, Partial<FeatureFlagsSharedProps> {
  readonly auth?: SharedAuthProps;
  [key: string]: unknown;
}

export default function Home() {
  const { props } = usePage<HomePageProps>();
  const { appName, description, highlights, taskCount, links, features } = props;
  const showBetaBanner = features?.includes("tasks.beta-banner") ?? false;

  return (
    <>
      <Head title={`${appName} — Home`} />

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
                aria-current="page"
                className="inline-flex min-h-9 items-center rounded-md bg-slate-100 px-3 py-1.5 text-sm font-bold text-blue-700 dark:bg-slate-800 dark:text-blue-300"
              >
                Home
              </Link>
              <Link
                href={links.tasks}
                className="inline-flex min-h-9 items-center rounded-md px-3 py-1.5 text-sm font-medium text-slate-800 hover:bg-slate-100 dark:text-slate-200 dark:hover:bg-slate-800"
              >
                Tasks ({taskCount})
              </Link>
              <Link
                href="/attachments"
                className="inline-flex min-h-9 items-center rounded-md px-3 py-1.5 text-sm font-medium text-slate-800 hover:bg-slate-100 dark:text-slate-200 dark:hover:bg-slate-800"
              >
                Attachments
              </Link>
              <Link
                href="/assistant"
                className="inline-flex min-h-9 items-center rounded-md px-3 py-1.5 text-sm font-medium text-slate-800 hover:bg-slate-100 dark:text-slate-200 dark:hover:bg-slate-800"
              >
                Assistant
              </Link>
              <a
                href={links.ssr}
                className="inline-flex min-h-9 items-center rounded-md px-3 py-1.5 text-sm font-medium text-slate-800 hover:bg-slate-100 dark:text-slate-200 dark:hover:bg-slate-800"
              >
                SSR
              </a>
              <Link
                href={props.auth?.user ? "/account" : "/login"}
                className="inline-flex min-h-9 items-center rounded-md px-3 py-1.5 text-sm font-medium text-slate-800 hover:bg-slate-100 dark:text-slate-200 dark:hover:bg-slate-800"
              >
                {props.auth?.user ? "Account" : "Sign in"}
              </Link>
            </nav>
          </div>
        </header>

        <main
          id="main-content"
          className="mx-auto flex w-full max-w-6xl flex-1 flex-col gap-6 px-4 py-6 md:px-6 md:py-8"
        >
          <section
            aria-labelledby="home-heading"
            className="rounded-xl border border-slate-300 bg-white p-5 dark:border-slate-700 dark:bg-slate-900 md:p-7"
          >
            <div className="flex flex-wrap items-center gap-2">
              <p className="text-xs font-bold uppercase tracking-wider text-blue-700 dark:text-blue-300">
                Inertia v3 · React 19 · .NET 11
              </p>
              {showBetaBanner && (
                <span className="inline-flex items-center rounded-full border border-blue-300 bg-blue-50 px-2.5 py-0.5 text-xs font-semibold text-blue-800 dark:border-blue-700 dark:bg-blue-950 dark:text-blue-200">
                  Feature flags active
                </span>
              )}
            </div>
            <h1
              id="home-heading"
              className="mt-2 text-2xl font-bold leading-tight text-slate-900 dark:text-slate-100 md:text-3xl"
            >
              {appName}
            </h1>
            <p className="mt-3 max-w-3xl text-base leading-relaxed text-slate-700 [overflow-wrap:anywhere] dark:text-slate-300">
              {description}
            </p>

            <div className="mt-5 flex flex-wrap gap-3">
              <Link
                href={links.tasks}
                className="inline-flex min-h-10 items-center justify-center rounded-lg bg-blue-700 px-4 py-2 text-sm font-semibold text-white hover:bg-blue-800 dark:bg-blue-400 dark:text-slate-950 dark:hover:bg-blue-300"
              >
                Open Tasks ({taskCount})
              </Link>
              <Link
                href="/assistant"
                className="inline-flex min-h-10 items-center justify-center rounded-lg border border-slate-300 bg-slate-100 px-4 py-2 text-sm font-semibold text-slate-900 hover:bg-slate-200 dark:border-slate-600 dark:bg-slate-800 dark:text-slate-100 dark:hover:bg-slate-700"
              >
                Open Task Assistant
              </Link>
              <a
                href={links.ssr}
                className="inline-flex min-h-10 items-center justify-center rounded-lg border border-slate-300 bg-slate-100 px-4 py-2 text-sm font-semibold text-slate-900 hover:bg-slate-200 dark:border-slate-600 dark:bg-slate-800 dark:text-slate-100 dark:hover:bg-slate-700"
              >
                View Blazor SSR page
              </a>
            </div>
          </section>

          <section aria-labelledby="routes-heading" className="flex flex-col gap-3">
            <h2
              id="routes-heading"
              className="text-xl font-bold text-slate-900 dark:text-slate-100"
            >
              Route highlights
            </h2>
            <div className="grid gap-4 sm:grid-cols-2 lg:grid-cols-3">
              {highlights.map((item) => (
                <article
                  key={item.pattern}
                  className="flex flex-col gap-2 rounded-xl border border-slate-300 bg-white p-4 dark:border-slate-700 dark:bg-slate-900"
                >
                  <code className="w-fit rounded bg-slate-100 px-2 py-0.5 font-mono text-xs font-semibold text-blue-800 dark:bg-slate-800 dark:text-blue-300">
                    {item.pattern}
                  </code>
                  <h3 className="text-base font-bold text-slate-900 dark:text-slate-100">
                    {item.label}
                  </h3>
                  <p className="text-sm leading-relaxed text-slate-700 [overflow-wrap:anywhere] dark:text-slate-300">
                    {item.summary}
                  </p>
                </article>
              ))}
            </div>
          </section>
        </main>

        <footer className="border-t border-slate-300 bg-white text-sm text-slate-700 dark:border-slate-700 dark:bg-slate-900 dark:text-slate-300">
          <div className="mx-auto flex w-full max-w-6xl flex-wrap items-center justify-between gap-3 px-4 py-4 md:px-6">
            <span>{appName} · Explicit wiring in Bootstrap/AppOptions.cs</span>
            <div className="flex flex-wrap gap-4">
              <a
                href={links.apiPing}
                className="font-medium text-blue-700 underline underline-offset-2 dark:text-blue-300"
              >
                API Ping
              </a>
              <a
                href={links.health}
                className="font-medium text-blue-700 underline underline-offset-2 dark:text-blue-300"
              >
                Health Check
              </a>
            </div>
          </div>
        </footer>
      </div>
    </>
  );
}
