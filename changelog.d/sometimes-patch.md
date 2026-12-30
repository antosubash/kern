# Partial PATCH Payloads with `Sometimes<T>`

- Added `Kern.Core.Sometimes<T>`, `ISometimes`, and `Sometimes` factory helpers to distinguish omitted JSON properties, explicit `null`, and provided values on `PATCH` endpoints.
- Added `SometimesJsonConverterFactory` (`HandleNull = true`, strict rejection of `null` for non-nullable value types, and a `TypeInfoResolver` modifier omitting absent properties on serialization) and registered it in `KernApp` alongside `JsonUnmappedMemberHandling.Disallow`.
- Added `SometimesValidatableInfoResolver` integrated via `PostConfigure<ValidationOptions>` so ASP.NET Core `AddValidation()` skips validation when `IsPresent == false` and unwraps `Value` when `IsPresent == true` (including nested DTOs, collections, and record parameters).
- Updated `Kern.Generators` to emit optional TypeScript properties (`readonly prop?: T`) for `Sometimes<T>` members on `[KernProps]` types while still reporting `KERN001` for unsupported inner types.
- Extracted `samples/Kern.Playground/Routes/TaskRoutes.cs` from `ApiRoutes.cs`, added `PatchTaskRequest`, `ITaskRepository.PatchAsync` across both `InMemoryTaskRepository` and `PostgresTaskRepository`, and `PATCH /api/tasks/{id}` with auth-matrix and feature-verifier coverage.
