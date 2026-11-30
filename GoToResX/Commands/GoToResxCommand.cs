using GoToResX.Core;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.TextManager.Interop;
using System;
using System.ComponentModel.Design;
using System.IO;
using System.Threading.Tasks;

namespace GoToResX.Commands;

/// <summary>
/// Right-click in a .razor file > Go To ResX. Opens the .resx file the component's localizer reads from.
/// The ids match GoToResX.vsct.
/// </summary>
internal sealed class GoToResxCommand(AsyncPackage package, IComponentModel componentModel, IVsTextManager textManager)
{
    public static readonly Guid CommandSet = new("a3cf9f65-46f9-44ce-9e38-89d36ab90165");

    public const int GoToResxCommandId = 0x0100;

    private const string Title = "Go To ResX";

    private readonly IVsEditorAdaptersFactoryService _adapters = componentModel.GetService<IVsEditorAdaptersFactoryService>();

    public void Register(IMenuCommandService commandService)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        var command = new OleMenuCommand((_, _) => Execute(), new CommandID(CommandSet, GoToResxCommandId));
        command.BeforeQueryStatus += (_, _) =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            command.Visible = command.Enabled = GetActiveRazorDocument() is not null;
        };
        commandService.AddCommand(command);
    }

    private void Execute()
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        if (GetActiveRazorDocument() is not { } active)
            return;

        package.JoinableTaskFactory.RunAsync(async () =>
        {
            ResxLocation? location;
            try
            {
                // Reads the project's files from disk, so keep it off the UI thread.
                location = await Task.Run(() => ResxLocator.Locate(active.Path, active.Text, active.CaretLine, active.CaretColumn));
            }
            catch (Exception ex)
            {
                await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                ShowStatus($"Couldn't look for the resource file: {ex.Message}");
                return;
            }

            await package.JoinableTaskFactory.SwitchToMainThreadAsync();

            if (location is null)
                ShowStatus($"{Path.GetFileName(active.Path)} isn't inside a project (no .csproj found above it).");
            else if (location.ResxPath is null)
                ShowStatus(location.Reason ?? $"No resource file found for {location.LocalizerType}. Expected resource: {location.ExpectedResourceName}.");
            else
                VsShellUtilities.OpenDocument(package, location.ResxPath);
        }).FileAndForget("GoToResX/GoToResx");
    }

    /// <summary>The active editor's file, text, caret line and caret column within that line, if it's a .razor file.</summary>
    private (string Path, string Text, string CaretLine, int CaretColumn)? GetActiveRazorDocument()
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        if (textManager.GetActiveView(1, null, out var vsTextView) != 0 || vsTextView is null)
            return null;

        if (_adapters.GetWpfTextView(vsTextView) is not IWpfTextView view)
            return null;

        var buffer = view.TextDataModel.DocumentBuffer;
        if (!buffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument document))
            return null;

        if (!document.FilePath.EndsWith(".razor", StringComparison.OrdinalIgnoreCase))
            return null;

        var caret = view.Caret.Position.BufferPosition;
        var line = caret.Snapshot.TextBuffer == buffer
            ? caret.GetContainingLine()
            : view.TextSnapshot.GetLineFromPosition(caret.Position);

        return (document.FilePath, buffer.CurrentSnapshot.GetText(), line.GetText(), caret.Position - line.Start.Position);
    }

    private void ShowStatus(string message)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        if (Package.GetGlobalService(typeof(SVsStatusbar)) is IVsStatusbar statusBar)
        {
            statusBar.FreezeOutput(0);
            statusBar.SetText($"{Title}: {message}");
        }
    }
}
