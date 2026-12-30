# Package Extensibility (`IKernPackage` & `KernPackageRegistrar`)

- Added explicit compile-time package extensibility in `Kern.Core` (`IKernPackage`, `KernPackageRegistrar`, `KernOptions.Packages`, `KernOptions.Register`, and `KernRouteOptions.Bare`) with transitive sub-package deduplication, order-independent `Builder<T>()` cross-package extensibility, app-wins precedence, `/vendor/<namespace>/` asset serving with `wwwroot/vendor/<namespace>/` overrides, and aggregate startup validation.
- Added first-party subsystem packages and registrar extensions: `KernPostgresPackage<TContext>` (`Kern.Data`), `KernJobsPackage` + `app.Jobs(...)` (`Kern.Jobs`), `KernRealtimePackage` + `app.Realtime(...)` (`Kern.Realtime`), and `KernInertiaPackage` + `app.ShareInertiaProps(...)` (`Kern.Inertia`).
- Refactored `samples/Kern.Playground/Bootstrap/AppOptions.cs` to install subsystems via `options.Packages` and added `InspirePackage` demonstrating routes, configuration, commands, jobs, realtime channels, and shared Inertia props.
- Added `PackageTests`, `SubsystemPackageTests`, `docs/kern/packages.md`, and architectural decision 13 in `docs/decisions.md`.
