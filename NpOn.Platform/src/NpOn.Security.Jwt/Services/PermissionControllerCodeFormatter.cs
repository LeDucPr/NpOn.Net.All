using System.Reflection;
using Microsoft.AspNetCore.Mvc.Controllers;
using NpOn.Security.Jwt.Attributes;

namespace NpOn.Security.Jwt.Services;

/// <summary>
/// Canonical formatter for controller and gRPC service permission codes:
/// returns an explicit host-agnostic <see cref="PermissionControllerAttribute.Code"/> verbatim when present,
/// or falls back to <c>"{hostCode}.{controllerOrService}.{actionOrMethod}"</c>.
/// Strips trailing <c>"Controller"</c> for MVC or dual-mapped MVC+gRPC types while retaining
/// concrete gRPC service names and honoring <c>[OperationContract(Name = "...")]</c>.
/// </summary>
public static class PermissionControllerCodeFormatter
{
    private const string ControllerSuffix = "Controller";
    private const string OperationContractAttributeFullName = "System.ServiceModel.OperationContractAttribute";

    public static string Format(
        PermissionControllerAttribute? permissionController,
        Type controllerOrServiceType,
        string actionOrMethodName)
    {
        if (!string.IsNullOrWhiteSpace(permissionController?.Code))
            return permissionController.Code.Trim();

        return Format(controllerOrServiceType, actionOrMethodName);
    }

    public static string Format(
        PermissionControllerAttribute? permissionController,
        ControllerActionDescriptor descriptor)
    {
        if (!string.IsNullOrWhiteSpace(permissionController?.Code))
            return permissionController.Code.Trim();

        return Format(descriptor);
    }

    public static string Format(
        PermissionControllerAttribute? permissionController,
        string hostCode,
        string controllerOrService,
        string actionOrMethod)
    {
        if (!string.IsNullOrWhiteSpace(permissionController?.Code))
            return permissionController.Code.Trim();

        return Format(hostCode, controllerOrService, actionOrMethod);
    }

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

    /// <summary>
    /// Resolves the canonical gRPC operation name honoring <c>[OperationContract(Name = "...")]</c> when specified,
    /// falling back to the implementation method name, contract method name, or raw RPC path method name.
    /// </summary>
    public static string ResolveGrpcOperationName(
        MethodInfo? contractMethod,
        MethodInfo? implementationMethod,
        string? fallbackMethodName = null)
    {
        string? explicitOperationName = ExtractOperationContractName(contractMethod)
            ?? ExtractOperationContractName(implementationMethod);

        return ResolveGrpcOperationName(explicitOperationName, implementationMethod, contractMethod, fallbackMethodName);
    }

    public static string ResolveGrpcOperationName(
        string? operationContractName,
        MethodInfo? implementationMethod,
        MethodInfo? contractMethod,
        string? fallbackMethodName = null)
    {
        if (!string.IsNullOrWhiteSpace(operationContractName))
            return operationContractName.Trim();

        if (implementationMethod is not null)
            return implementationMethod.Name;

        if (contractMethod is not null)
            return contractMethod.Name;

        return fallbackMethodName?.Trim() ?? string.Empty;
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

    private static string? ExtractOperationContractName(MethodInfo? method)
    {
        if (method is null)
            return null;

        foreach (object attr in method.GetCustomAttributes(inherit: true))
        {
            Type attrType = attr.GetType();
            if (!string.Equals(attrType.FullName, OperationContractAttributeFullName, StringComparison.Ordinal))
                continue;

            PropertyInfo? nameProp = attrType.GetProperty("Name", BindingFlags.Public | BindingFlags.Instance);
            if (nameProp?.GetValue(attr) is string name && !string.IsNullOrWhiteSpace(name))
            {
                return name.Trim();
            }
        }

        return null;
    }
}
