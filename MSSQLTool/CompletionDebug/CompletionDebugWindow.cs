using System;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Shell;

namespace MSSQLTool
{
    /// <summary>
    /// Tool window that shows what the completion pipeline decided about the caret and why the
    /// popup offered the rows it did.  Used to debug unreasonable suggestions, and to copy a
    /// ready-to-paste report for an agent.
    /// </summary>
    [Guid("0f5f0b8e-7f0a-4a9f-9a4b-3f0f0ca6c2d1")]
    public class CompletionDebugWindow : ToolWindowPane
    {
        public CompletionDebugWindow() : base(null)
        {
            Caption = LocalizationManager.T("MSSQL Tool | Completion Debugger");
            Content = new CompletionDebugWindowControl();
        }
    }
}