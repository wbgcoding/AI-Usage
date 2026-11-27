using AiUsage.Services;

namespace AiUsage.ViewModels;

/// <summary>The name an account goes by in the Settings window's pick lists (the tray popup's account
/// list, the own-threshold agent list): the provider name plus whatever tells this account apart from
/// another one of the same provider. Unlike <see cref="ProviderTileViewModel.HeaderDisplayName"/> the
/// e-mail address or login comes first, so two accounts the person gave the same own name still read
/// differently.</summary>
public static class AccountChoiceLabel
{
    /// <summary>"Claude · user@example" when the provider named the account, else "Claude · Work" with
    /// an own account name, else "Claude (2)" for a further account; a first account with neither is
    /// the bare provider name.</summary>
    /// <param name="displayName">The provider's name ("Claude").</param>
    /// <param name="accountKey">The account key ("claude", "claude#2").</param>
    /// <param name="identity">The e-mail address or login the provider's answer named, if any.</param>
    /// <param name="accountName">The person's own name for the account, empty when none.</param>
    public static string Compose(string displayName, string accountKey, string? identity, string? accountName)
    {
        if (identity?.Trim() is { Length: > 0 } known)
            return TextCompose.Pair(displayName, known);
        if (accountName?.Trim() is { Length: > 0 } own)
            return TextCompose.Pair(displayName, own);
        var hashIndex = accountKey.IndexOf('#');
        return hashIndex >= 0 && hashIndex < accountKey.Length - 1
            ? TextCompose.WithDetail(displayName, accountKey[(hashIndex + 1)..])
            : displayName;
    }
}
