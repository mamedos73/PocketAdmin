namespace PocketAdmin;

internal static class BackNavigationPolicy
{
    internal static bool ShouldBackground(bool running, bool canInteract, bool transportAllowed, int modals, int pages) =>
        running && canInteract && transportAllowed && modals == 0 && pages == 1;
}
