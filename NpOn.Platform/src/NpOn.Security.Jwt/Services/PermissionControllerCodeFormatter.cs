using Microsoft.AspNetCore.Mvc.Controllers;

namespace NpOn.Security.Jwt.Services;

/// <summary>
/// Canonical formatter for controller and gRPC service permission codes:
/// <c>"{hostCode}.{controllerOrService}.{actionOrMethod}"</c>.
/// Strips trailing <c>"Controller"</c> for MVC or dual-mapped MVC+gRPC types while retaining
/// concrete gRPC service names.
/// </summary>
public static class PermissionControllerCodeFormatter
{
    private const string ControllerSuffix = "Controller";

    public static string Format(Type controllerOrServiceType, string actionOrMethodName)
    {
        ArgumentNullException.ThrowIfNull(controllerOrServiceType);
        ArgumentException.ThrowIfNullOrWhiteSpace(actionOrMethodName);

        string hostCode = controllerOrServiceType.Assembly.GetName().Name ?? string.Empty;
        string controllerOrService = FormatControllerOrServiceName(controllerOrServiceType);
        return $"{hostCode}.{controllerOrService}.{actionOrMethodName.Trim()}";
    }

    public static string Format(ControllerActionDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        string hostCode = descriptor.ControllerTypeInfo.Assembly.GetName().Name ?? string.Empty;
        string controller = descriptor.RouteValues.TryGetValue("controller", out string? routeController) &&
                            !string.IsNullOrWhiteSpace(routeController)
            ? FormatControllerOrServiceName(routeController)
            : FormatControllerOrServiceName(descriptor.ControllerTypeInfo);
        string action = descriptor.RouteValues.TryGetValue("action", out string? routeAction) &&
                        !string.IsNullOrWhiteSpace(routeAction)
            ? routeAction.Trim()
            : descriptor.MethodInfo.Name;

        return $"{hostCode}.{controller}.{action}";
    }

    public static string Format(string hostCode, string controllerOrService, string actionOrMethod)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(controllerOrService);
        ArgumentException.ThrowIfNullOrWhiteSpace(actionOrMethod);

        return $"{hostCode.Trim()}.{FormatControllerOrServiceName(controllerOrService)}.{actionOrMethod.Trim()}";
    }

    public static string FormatControllerOrServiceName(Type controllerOrServiceType)
    {
        ArgumentNullException.ThrowIfNull(controllerOrServiceType);
        return FormatControllerOrServiceName(controllerOrServiceType.Name);
    }

    public static string FormatControllerOrServiceName(string typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
            return string.Empty;

        string trimmed = typeName.Trim();
        if (trimmed.EndsWith(ControllerSuffix, StringComparison.Ordinal) &&
            trimmed.Length > ControllerSuffix.Length)
        {
            return trimmed[..^ControllerSuffix.Length];
        }

        return trimmed;
    }
}
