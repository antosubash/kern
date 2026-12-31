using System.Security.Cryptography;
using System.Text;

namespace Kern.Core.Permissions;

/// <summary>
/// Strict input validation and Rule 14 redaction helpers for permissions and roles.
/// </summary>
public static class KernPermissionValidation
{
    public const int MaxPermissionNameLength = 128;
    public const int MaxRoleNameLength = 64;
    public const int MaxDescriptionLength = 512;
    public const int MaxUserIdLength = 256;

    public static bool TryValidatePermissionName(string? name, out string? error)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            error = "Permission name must not be blank.";
            return false;
        }

        if (!string.Equals(name, name.Trim(), StringComparison.Ordinal))
        {
            error = "Permission name must not have leading or trailing whitespace.";
            return false;
        }

        if (name.Length > MaxPermissionNameLength)
        {
            error = $"Permission name must be at most {MaxPermissionNameLength} characters.";
            return false;
        }

        if (!IsLowerAlphaNumeric(name[0]))
        {
            error = "Permission name must start with a lowercase ASCII letter or digit.";
            return false;
        }

        bool previousSeparator = false;
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (IsLowerAlphaNumeric(c))
            {
                previousSeparator = false;
                continue;
            }

            if (c is '.' or '-' or '_')
            {
                if (previousSeparator || i == name.Length - 1)
                {
                    error = "Permission name must not end with a separator or contain consecutive separators.";
                    return false;
                }

                previousSeparator = true;
                continue;
            }

            error = "Permission name may contain only lowercase ASCII letters, digits, '.', '-', and '_' (wildcards are not allowed).";
            return false;
        }

        error = null;
        return true;
    }

    public static bool TryValidateRoleName(string? name, out string? error)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            error = "Role name must not be blank.";
            return false;
        }

        if (!string.Equals(name, name.Trim(), StringComparison.Ordinal))
        {
            error = "Role name must not have leading or trailing whitespace.";
            return false;
        }

        if (name.Length > MaxRoleNameLength)
        {
            error = $"Role name must be at most {MaxRoleNameLength} characters.";
            return false;
        }

        if (!IsAsciiAlphaNumeric(name[0]))
        {
            error = "Role name must start with an ASCII letter or digit.";
            return false;
        }

        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (!IsAsciiAlphaNumeric(c) && c is not ('.' or '-' or '_'))
            {
                error = "Role name may contain only ASCII letters, digits, '.', '-', and '_'.";
                return false;
            }
        }

        error = null;
        return true;
    }

    public static bool TryValidateDescription(string? description, out string? error)
    {
        if (description is null)
        {
            error = null;
            return true;
        }

        if (description.Length > MaxDescriptionLength)
        {
            error = $"Description must be at most {MaxDescriptionLength} characters.";
            return false;
        }

        foreach (char c in description)
        {
            if (char.IsControl(c) && c is not ('\r' or '\n' or '\t'))
            {
                error = "Description must not contain control characters.";
                return false;
            }
        }

        error = null;
        return true;
    }

    public static bool TryValidateUserId(string? userId, out string? error)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            error = "User identifier must not be blank.";
            return false;
        }

        if (!string.Equals(userId, userId.Trim(), StringComparison.Ordinal))
        {
            error = "User identifier must not have leading or trailing whitespace.";
            return false;
        }

        if (userId.Length > MaxUserIdLength)
        {
            error = $"User identifier must be at most {MaxUserIdLength} characters.";
            return false;
        }

        foreach (char c in userId)
        {
            if (char.IsControl(c))
            {
                error = "User identifier must not contain control characters.";
                return false;
            }
        }

        error = null;
        return true;
    }

    public static void ValidatePermission(KernPermission permission, string paramName)
    {
        if (permission.IsEmpty)
        {
            throw new ArgumentException("Permission handle must not be empty.", paramName);
        }

        if (!TryValidatePermissionName(permission.Name, out string? error))
        {
            throw new ArgumentException(error, paramName);
        }
    }

    public static void ValidateRole(KernRole role, string paramName)
    {
        if (role.IsEmpty)
        {
            throw new ArgumentException("Role handle must not be empty.", paramName);
        }

        if (!TryValidateRoleName(role.Name, out string? error))
        {
            throw new ArgumentException(error, paramName);
        }
    }

    public static void ValidateUserId(string userId, string paramName)
    {
        if (!TryValidateUserId(userId, out string? error))
        {
            throw new ArgumentException(error, paramName);
        }
    }

    /// <summary>
    /// Computes a stable SHA-256 hex digest of a user identifier for cache keys/tags so raw
    /// user identifiers never appear in cache keyspaces or telemetry (Rule 14).
    /// </summary>
    public static string HashUserId(string userId)
    {
        ValidateUserId(userId, nameof(userId));
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(userId));
        return Convert.ToHexStringLower(hash);
    }

    private static bool IsLowerAlphaNumeric(char c) =>
        (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');

    private static bool IsAsciiAlphaNumeric(char c) =>
        (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9');
}
