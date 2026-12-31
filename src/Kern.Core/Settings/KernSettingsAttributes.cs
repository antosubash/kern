namespace Kern.Core.Settings;

/// <summary>
/// Marks a static partial class declaring strongly-typed setting keys
/// (<see cref="GlobalSettingKey{T}"/>, <see cref="UserSettingKey{T}"/>,
/// <see cref="GlobalSecretSettingKey"/>, <see cref="UserSecretSettingKey"/>).
/// <c>Kern.Generators</c> emits an <c>All</c> registration list and a strict TypeScript
/// interface for <c>isPublic: true</c> non-secret settings.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
public sealed class KernSettingsAttribute : Attribute
{
}
