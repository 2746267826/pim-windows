namespace Pim.Client.Core.Services;

public sealed class NotificationDetailTargetRouter
{
    private static readonly HashSet<string> NoteQueryKeys = new(StringComparer.Ordinal)
    {
        "noteId",
        "version",
        "runId",
    };

    public bool TryResolve(string serverUrl, string? detailUrl, out Uri? target)
    {
        target = null;
        if (string.IsNullOrWhiteSpace(detailUrl)
            || detailUrl.Length > 500
            || detailUrl.Contains('\\')
            || detailUrl.Any(char.IsControl)
            || detailUrl.Contains('#'))
        {
            return false;
        }

        if (!Uri.TryCreate(ServerUrlPolicy.Normalize(serverUrl), UriKind.Absolute, out var server))
        {
            return false;
        }
        var deploymentPath = server.AbsolutePath.TrimEnd('/');

        Uri candidate;
        if (detailUrl.StartsWith("/", StringComparison.Ordinal))
        {
            if (detailUrl.StartsWith("//", StringComparison.Ordinal))
            {
                return false;
            }

            candidate = new Uri(server.AbsoluteUri.TrimEnd('/') + detailUrl);
        }
        else if (Uri.TryCreate(detailUrl, UriKind.Absolute, out var absolute))
        {
            candidate = absolute;
        }
        else
        {
            return false;
        }

        if (!string.Equals(candidate.Scheme, server.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(candidate.IdnHost, server.IdnHost, StringComparison.OrdinalIgnoreCase)
            || candidate.Port != server.Port
            || !string.IsNullOrEmpty(candidate.UserInfo)
            || !string.IsNullOrEmpty(candidate.Fragment))
        {
            return false;
        }

        var detailPath = candidate.AbsolutePath;
        if (deploymentPath.Length > 0)
        {
            if (!detailPath.StartsWith(deploymentPath + "/", StringComparison.Ordinal))
            {
                return false;
            }

            detailPath = detailPath[deploymentPath.Length..];
        }

        if (detailPath is "/calendar" or "/reminders" or "/confirmations")
        {
            if (candidate.Query.Length != 0)
            {
                return false;
            }

            target = candidate;
            return true;
        }

        const string confirmationPrefix = "/confirmations/";
        if (detailPath.StartsWith(confirmationPrefix, StringComparison.Ordinal)
            && Guid.TryParse(detailPath[confirmationPrefix.Length..], out _)
            && candidate.Query.Length == 0)
        {
            target = candidate;
            return true;
        }

        if (!string.Equals(
                detailPath,
                "/native-notes/processing",
                StringComparison.Ordinal)
            || !TryParseNoteQuery(candidate.Query, out var query))
        {
            return false;
        }

        if (!query.TryGetValue("noteId", out var noteId) || !Guid.TryParse(noteId, out _))
        {
            return false;
        }

        if (query.TryGetValue("version", out var version) && !Guid.TryParse(version, out _))
        {
            return false;
        }

        if (query.TryGetValue("runId", out var runId) && !Guid.TryParse(runId, out _))
        {
            return false;
        }

        target = candidate;
        return true;
    }

    private static bool TryParseNoteQuery(string queryString, out Dictionary<string, string> query)
    {
        query = new Dictionary<string, string>(StringComparer.Ordinal);
        if (queryString.Length < 2 || queryString[0] != '?')
        {
            return false;
        }

        foreach (var pair in queryString[1..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            if (separator <= 0)
            {
                return false;
            }

            string key;
            string value;
            try
            {
                key = Uri.UnescapeDataString(pair[..separator]);
                value = Uri.UnescapeDataString(pair[(separator + 1)..]);
            }
            catch (UriFormatException)
            {
                return false;
            }

            if (!NoteQueryKeys.Contains(key) || !query.TryAdd(key, value))
            {
                return false;
            }
        }

        return true;
    }
}
