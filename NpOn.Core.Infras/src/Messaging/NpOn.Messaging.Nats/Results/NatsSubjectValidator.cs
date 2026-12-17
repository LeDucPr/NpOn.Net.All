using System.Text.RegularExpressions;

namespace Common.Infrastructures.NpOn.NatsExtCm.Results;

/// <summary>
/// Validates NATS subject names, wildcard patterns (* and >), and JetStream stream/bucket names.
/// </summary>
public static partial class NatsSubjectValidator
{
    [GeneratedRegex(@"^[a-zA-Z0-9_\-]+$", RegexOptions.Compiled)]
    private static partial Regex SafeStreamOrBucketRegex();

    public static bool IsValidPublishSubject(string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject))
            return false;
        if (subject.Any(char.IsWhiteSpace))
            return false;
        if (subject.StartsWith('.') || subject.EndsWith('.') || subject.Contains("..", StringComparison.Ordinal))
            return false;
        if (subject.Contains('*') || subject.Contains('>'))
            return false;
        return true;
    }

    public static void ValidatePublishSubject(string? subject)
    {
        if (!IsValidPublishSubject(subject))
        {
            throw new ArgumentException($"Invalid NATS publish subject '{subject}'.", nameof(subject));
        }
    }

    public static bool IsValidSubjectFilter(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
            return false;
        if (filter.Any(char.IsWhiteSpace))
            return false;
        if (filter.StartsWith('.') || filter.EndsWith('.') || filter.Contains("..", StringComparison.Ordinal))
            return false;

        var tokens = filter.Split('.');
        for (int i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token.Length == 0)
                return false;
            if (token.Contains('>') && (token != ">" || i != tokens.Length - 1))
                return false;
            if (token.Contains('*') && token != "*")
                return false;
        }
        return true;
    }

    public static bool IsValidSubscribeSubject(string? subject) => IsValidSubjectFilter(subject);

    public static void ValidateSubscribeSubject(string? subject)
    {
        if (!IsValidSubscribeSubject(subject))
        {
            throw new ArgumentException($"Invalid NATS subscribe subject '{subject}'.", nameof(subject));
        }
    }

    public static bool IsValidStreamOrBucketName(string? name)
        => !string.IsNullOrWhiteSpace(name) && SafeStreamOrBucketRegex().IsMatch(name);

    public static bool MatchesFilter(string subject, string filter)
    {
        if (!IsValidPublishSubject(subject) || !IsValidSubjectFilter(filter))
            return false;

        var subjectTokens = subject.Split('.');
        var filterTokens = filter.Split('.');

        int s = 0, f = 0;
        while (f < filterTokens.Length)
        {
            if (filterTokens[f] == ">")
                return s < subjectTokens.Length;

            if (s >= subjectTokens.Length)
                return false;

            if (filterTokens[f] != "*" && filterTokens[f] != subjectTokens[s])
                return false;

            s++;
            f++;
        }

        return s == subjectTokens.Length;
    }
}
