namespace MicroServices.Account.Definitions.NpOn.ShareAccountConstant;

public static class ContextServiceCode
{
    public const string HeaderLanguage = "language";
    public const string SessionIdPrefix = "SESSIONID";
    public const string DefaultLang = "vi";

    /// <summary>
    /// Legacy static salt retained exclusively for verifying and auto-rehashing pre-V3 hashes on first login.
    /// </summary>
    public const string DefaultSaltPassword = "viubghweroiufvg8iyuwogf8y7og2bjf89023hf09h239jdksodf243f867";
}
