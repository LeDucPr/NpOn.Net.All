using System.Collections;

namespace NpOn.Security.Jwt.Attributes;

/// <summary>
/// Declares the bitwise permission mask and optional explicit host-agnostic logical capability <see cref="Code"/>
/// authorized to invoke a controller action or gRPC service operation.
/// Accepts integral masks or enum values without coupling to service-specific enum types.
/// </summary>
[AttributeUsage(AttributeTargets.Interface | AttributeTargets.Class | AttributeTargets.Method | AttributeTargets.Property)]
public sealed class PermissionControllerAttribute : Attribute
{
    private readonly long _permissionMask;
    private readonly string[] _permissionCodes = [];

    /// <summary>
    /// Optional explicit host-agnostic logical capability code (e.g., <c>"account.status.change"</c>).
    /// When set, <see cref="Services.PermissionControllerCodeFormatter"/> returns it verbatim across
    /// Edge Gateway and microservice layers so per-account overrides apply consistently at both layers.
    /// </summary>
    public string? Code { get; set; }

    public PermissionControllerAttribute()
    {
        _permissionMask = 0;
    }

    public PermissionControllerAttribute(long permissionMask)
    {
        _permissionMask = permissionMask;
    }

    public PermissionControllerAttribute(params long[]? permissions)
    {
        if (permissions is not { Length: > 0 })
        {
            _permissionMask = 0;
            return;
        }

        long combined = 0;
        foreach (long permission in permissions)
        {
            combined |= permission;
        }

        _permissionMask = combined;
    }

    public PermissionControllerAttribute(object permission)
    {
        _permissionMask = ExtractPermissionMask(permission);
    }

    public PermissionControllerAttribute(params object[]? permissions)
    {
        _permissionMask = ExtractPermissionMask(permissions);
    }

    public PermissionControllerAttribute(object permission, string[] permissionCodes)
    {
        ArgumentNullException.ThrowIfNull(permissionCodes);
        _permissionMask = ExtractPermissionMask(permission);
        _permissionCodes = permissionCodes.ToArray();
        if (_permissionCodes.Length == 1 && !string.IsNullOrWhiteSpace(_permissionCodes[0]))
        {
            Code = _permissionCodes[0].Trim();
        }
    }

    public PermissionControllerAttribute(string permissionCode) : this(0L)
    {
        if (!string.IsNullOrWhiteSpace(permissionCode))
        {
            string normalized = permissionCode.Trim();
            Code = normalized;
            _permissionCodes = [normalized];
        }
    }

    public PermissionControllerAttribute(string permissionCode, params object[] permissions)
    {
        _permissionMask = ExtractPermissionMask(permissions);
        if (!string.IsNullOrWhiteSpace(permissionCode))
        {
            string normalized = permissionCode.Trim();
            Code = normalized;
            _permissionCodes = [normalized];
        }
    }

    public PermissionControllerAttribute(string permissionCode, params long[] permissions)
    {
        long combined = 0;
        if (permissions is { Length: > 0 })
        {
            foreach (long permission in permissions)
            {
                combined |= permission;
            }
        }

        _permissionMask = combined;
        if (!string.IsNullOrWhiteSpace(permissionCode))
        {
            string normalized = permissionCode.Trim();
            Code = normalized;
            _permissionCodes = [normalized];
        }
    }

    public bool IsHasPermission(long permissionMask, string? permissionCode = null)
    {
        if (_permissionMask == 0 || permissionMask == 0)
            return false;

        bool hasFlag = (_permissionMask & permissionMask) != 0;
        if (!hasFlag)
            return false;

        if (!string.IsNullOrWhiteSpace(permissionCode))
            return _permissionCodes.Contains(permissionCode);

        return true;
    }

    public bool IsHasPermission(Enum permission, string? permissionCode = null)
    {
        ArgumentNullException.ThrowIfNull(permission);
        return IsHasPermission(Convert.ToInt64(permission), permissionCode);
    }

    public long PermissionMask => _permissionMask;
    public long GetAllPermissionAsOne => _permissionMask;
    public long GetAllPermissionMask() => _permissionMask;

    internal static long ExtractPermissionMask(object? value)
    {
        if (value == null)
            return 0;

        if (value is Enum or sbyte or byte or short or ushort or int or uint or long or ulong)
            return Convert.ToInt64(value);

        if (value is string)
            throw new ArgumentException("Permission value cannot be a string. Pass an integral or Enum mask.", nameof(value));

        if (value is IEnumerable enumerable)
        {
            long combined = 0;
            foreach (object? item in enumerable)
            {
                combined |= ExtractPermissionMask(item);
            }

            return combined;
        }

        throw new ArgumentException(
            $"Unsupported permission value type '{value.GetType().FullName}'. Expected integral or Enum.",
            nameof(value));
    }
}
