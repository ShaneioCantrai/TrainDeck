using System.ComponentModel;
using System.Diagnostics;

namespace TrainDeck.BridgeApp;

internal static class FeedbackDialog
{
    public static void Show(IWin32Window owner)
    {
        var github = new TaskDialogCommandLinkButton("Open GitHub", "Fill in a short form. Needs a free GitHub account.");
        var email = new TaskDialogCommandLinkButton("Send email", $"Write to {FeedbackLinks.Email}.");
        var page = new TaskDialogPage
        {
            Caption = "TrainDeck Bridge",
            Heading = "Got an idea?",
            Text = "Tell me about a feature, a locomotive or an improvement you'd like to see.",
            AllowCancel = true,
            Buttons = { github, email, TaskDialogButton.Cancel }
        };

        var choice = TaskDialog.ShowDialog(owner, page);
        if (choice == github)
        {
            Open(owner, FeedbackLinks.FeatureRequestUrl, "Could not open a web browser.");
        }
        else if (choice == email)
        {
            var version = typeof(FeedbackDialog).Assembly.GetName().Version?.ToString(3) ?? "unknown version";
            Open(owner, FeedbackLinks.Mailto(version), "Could not open an email app.");
        }
    }

    private static void Open(IWin32Window owner, string link, string failure)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo { FileName = link, UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(
                owner,
                $"{failure} You can write to {FeedbackLinks.Email}.",
                "TrainDeck Bridge",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
    }
}
