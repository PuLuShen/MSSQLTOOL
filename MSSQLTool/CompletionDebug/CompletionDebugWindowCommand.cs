using System;
using System.ComponentModel.Design;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace MSSQLTool
{
    /// <summary>
    /// Opens the completion debug panel from the MSSQL Tool menu.
    /// </summary>
    internal sealed class CompletionDebugWindowCommand
    {
        public const int CommandId = 4168;

        public static readonly Guid CommandSet = new Guid("45457e02-6dec-4a4d-ab22-c9ee126d23c5");

        private readonly MSSQLToolPackage package;

        private CompletionDebugWindowCommand(MSSQLToolPackage package, OleMenuCommandService commandService)
        {
            this.package = package ?? throw new ArgumentNullException(nameof(package));
            commandService = commandService ?? throw new ArgumentNullException(nameof(commandService));

            var menuCommandId = new CommandID(CommandSet, CommandId);
            var menuItem = new MenuCommand(this.Execute, menuCommandId);
            commandService.AddCommand(menuItem);
        }

        public static CompletionDebugWindowCommand Instance { get; private set; }

        public static async Task InitializeAsync(MSSQLToolPackage package)
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(package.DisposalToken);

            OleMenuCommandService commandService = await package.GetServiceAsync(typeof(IMenuCommandService)) as OleMenuCommandService;
            Instance = new CompletionDebugWindowCommand(package, commandService);
        }

        private void Execute(object sender, EventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                ToolWindowPane window = package.FindToolWindow(typeof(CompletionDebugWindow), 0, true);
                if (window == null || window.Frame == null)
                {
                    throw new NotSupportedException("Cannot create tool window");
                }

                var windowFrame = (IVsWindowFrame)window.Frame;
                windowFrame.SetProperty((int)__VSFPROPID.VSFPROPID_FrameMode, VSFRAMEMODE.VSFM_MdiChild);
                Microsoft.VisualStudio.ErrorHandler.ThrowOnFailure(windowFrame.Show());
            }
            catch (Exception ex)
            {
                MSSQLToolPackage._logger?.Error(ex, "Could not open the completion debug window");
                LocalizedMessageBox.Show(LocalizationManager.T("Unable to open the completion debug panel:") + " " + ex.Message,
                    LocalizationManager.T("Completion Debug"), MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }
}