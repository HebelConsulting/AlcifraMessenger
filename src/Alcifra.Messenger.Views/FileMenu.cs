using Alcifra.Messenger.Client.Display;

namespace Alcifra.Messenger.Views;

/// <summary>
/// Handing an opened file on (#27): Open with… and Share sit in the page's menu (⋮), never behind a tap, and each first
/// warns that the file leaves the app unsealed and is no longer protected by it. Where the tenant keeps files in the app
/// the menu offers neither.
/// </summary>
internal static class FileMenu
{
    /// <summary>
    /// Adds Filed to… (#461, where the host has an archive), then Open with… and Share (where <paramref name="opening"/>
    /// lets the file leave the app). Filed to… enters the archive and asks nothing: the file never leaves the app, and
    /// the archive protects what it holds.
    /// </summary>
    public static void Offer(ContentPage page, IFileHandoff handoff, FileOpening opening, byte[] content, string fileName, IArchiveFiling? filing = null)
    {
        if (filing is not null)
        {
            page.ToolbarItems.Add(Item(page, "FileToIntray", warnLeaving: false, async () =>
            {
                if (await filing.FileAsync(content, fileName, opening.ContentType))
                {
                    await page.DisplayAlertAsync(ViewText.Get("FiledTitle"), ViewText.Get("FiledBody"), ViewText.Get("Continue"));
                }
            }));
        }

        if (!opening.MayLeaveTheApp)
        {
            return;
        }

        page.ToolbarItems.Add(Item(page, "OpenWith", warnLeaving: true, () => handoff.OpenWithAsync(content, fileName, opening.ContentType)));
        page.ToolbarItems.Add(Item(page, "Share", warnLeaving: true, () => handoff.ShareAsync(content, fileName, opening.ContentType)));
    }

    private static ToolbarItem Item(ContentPage page, string text, bool warnLeaving, Func<Task> act) => new()
    {
        Text = ViewText.Get(text),
        Order = ToolbarItemOrder.Secondary,
        Command = new Command(async () =>
        {
            if (!warnLeaving
                || await page.DisplayAlertAsync(ViewText.Get("HandOnTitle"), ViewText.Get("HandOnWarning"), ViewText.Get("Continue"), ViewText.Get("Cancel")))
            {
                await act();
            }
        }),
    };
}
