namespace MicroServices.Account.Definitions.NpOn.ShareAccountConstant;

public static class AccountShareConstants
{
    public const string RevocationPubSubChannel = "npon:account:revocations";
    public const string PermissionPubSubChannel = "npon:account:permissions";
    public const string EdgeAuthInvalidationExchange = "npon.edge.auth.invalidation";
    public const string JwksWellKnownPath = "/.well-known/jwks.json";
}
