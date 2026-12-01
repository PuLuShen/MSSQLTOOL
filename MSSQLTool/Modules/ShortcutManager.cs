using EnvDTE;
using Microsoft.VisualStudio.Shell;
using System;
using System.ComponentModel.Design;
using System.Linq;

namespace MSSQLTool
{
    internal static class ShortcutManager
    {
        private static readonly Guid QueryHistoryCommandSet = new Guid("45457e02-6dec-4a4d-ab22-c9ee126d23c5");
        private const int QueryHistoryCommandId = 4144;
        private const int ScriptObjectCommandId = 4134;

        internal sealed class ToolMenuEntry
        {
            public ToolMenuEntry(int id, string caption, bool canHide = true)
            {
                Id = id;
                Caption = caption;
                CanHide = canHide;
            }

            public int Id { get; }
            public string Caption { get; }
            public bool CanHide { get; }
        }

        internal static readonly ToolMenuEntry[] ToolMenuEntries =
        {
            new ToolMenuEntry(4131, "格式化查询"),
            new ToolMenuEntry(4138, "将结果网格导出为临时表"),
            new ToolMenuEntry(4134, "在新窗口生成对象定义脚本"),
            new ToolMenuEntry(4151, "快速搜索"),
            new ToolMenuEntry(4153, "代码片段管理器"),
            new ToolMenuEntry(4160, "代码分析"),
            new ToolMenuEntry(4161, "修复光标处的问题"),
            new ToolMenuEntry(4154, "选择当前语句"),
            new ToolMenuEntry(4155, "切换块注释"),
            new ToolMenuEntry(4163, "重命名"),
            new ToolMenuEntry(4164, "为对象名添加架构"),
            new ToolMenuEntry(4165, "查询历史"),
            new ToolMenuEntry(4144, "执行历史"),
            new ToolMenuEntry(4152, "统计信息摘要"),
            new ToolMenuEntry(4140, "服务器健康面板"),
            new ToolMenuEntry(4147, "SQL Server 版本信息"),
            new ToolMenuEntry(4143, "数据传输"),
            new ToolMenuEntry(4148, "同步到 GitHub"),
            new ToolMenuEntry(4146, "刷新补全缓存"),
            new ToolMenuEntry(4168, "补全调试面板"),
            new ToolMenuEntry(4157, "结构对比"),
            new ToolMenuEntry(4130, "设置", false),
        };

        private static IMenuCommandService toolMenuService;

        internal static void InitializeToolMenu(IMenuCommandService service)
        {
            toolMenuService = service;
            foreach (var entry in ToolMenuEntries)
            {
                var command = FindMenuCommand(entry);
                if (entry.CanHide && command != null && !SettingsManager.IsToolMenuEntryVisible(entry.Id))
                    command.Visible = false;
            }
        }

        internal static MenuCommand FindMenuCommand(ToolMenuEntry entry)
            => toolMenuService?.FindCommand(new CommandID(QueryHistoryCommandSet, entry.Id));

        internal static string ReadToolShortcut(ToolMenuEntry entry)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (entry.Id == ScriptObjectCommandId) return SettingsManager.GetScriptObjectShortcut();
            if (entry.Id == QueryHistoryCommandId) return SettingsManager.GetQueryHistoryShortcut();
            object bindings = FindAutomationCommand(entry.Id).Bindings;
            if (bindings is Array array && array.Length > 0)
                return string.Join("; ", array.Cast<object>());
            return bindings as string ?? "None";
        }

        internal static bool ApplyToolShortcut(ToolMenuEntry entry, string shortcut, out string error)
        {
            if (entry.Id == ScriptObjectCommandId)
            {
                if (IsF12Shortcut(shortcut) && !IsF12Shortcut(SettingsManager.GetScriptObjectShortcut()))
                {
                    // The editor filter handles F12. Remove the previous global binding.
                    if (!ApplyShortcut(entry.Id, string.Empty, out error)) return false;
                }
                else if (!ApplyScriptObjectShortcut(shortcut, out error)) return false;
                if (SettingsManager.SaveScriptObjectShortcut(shortcut)) return true;
            }
            else
            {
                if (!ApplyShortcut(entry.Id, shortcut, out error)) return false;
                if (entry.Id != QueryHistoryCommandId || SettingsManager.SaveQueryHistoryShortcut(shortcut)) return true;
            }

            error = "The shortcut was applied, but the setting could not be saved.";
            return false;
        }

        public static bool ApplyQueryHistoryShortcut(string shortcut, out string error)
            => ApplyShortcut(QueryHistoryCommandId,
                string.Equals(shortcut, "None", StringComparison.OrdinalIgnoreCase) ? string.Empty : shortcut,
                out error);

        public static bool ApplyScriptObjectShortcut(string shortcut, out string error)
        {
            // F12 is declared in the VSCT for the SQL Query Editor scope. Trying
            // to assign Global::F12 through EnvDTE conflicts with SSMS's built-in
            // binding and returns E_INVALIDARG.
            if (IsF12Shortcut(shortcut))
            {
                error = null;
                return true;
            }

            return ApplyShortcut(ScriptObjectCommandId, shortcut, out error);
        }

        internal static bool IsF12Shortcut(string shortcut)
            => string.Equals((shortcut ?? string.Empty).Trim(), "F12", StringComparison.OrdinalIgnoreCase);

        private static bool ApplyShortcut(int commandId, string shortcut, out string error)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            error = null;
            try
            {
                Command target = FindAutomationCommand(commandId);
                target.Bindings = CreateAutomationBinding(shortcut);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static Command FindAutomationCommand(int commandId)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var dte = Package.GetGlobalService(typeof(DTE)) as DTE;
            if (dte == null) throw new InvalidOperationException("SSMS automation service is unavailable.");
            foreach (Command command in dte.Commands)
            {
                if (command.ID == commandId && Guid.TryParse(command.Guid, out Guid commandGuid) && commandGuid == QueryHistoryCommandSet)
                    return command;
            }
            throw new InvalidOperationException("The command is not registered yet.");
        }

        internal static object CreateAutomationBinding(string shortcut)
        {
            // EnvDTE accepts a scalar string for one shortcut. Passing object[] here
            // is rejected by SSMS with E_INVALIDARG even though the getter exposes a
            // SAFEARRAY when a command has multiple bindings.
            return string.IsNullOrWhiteSpace(shortcut)
                ? (object)new object[0]
                : "Global::" + shortcut.Trim();
        }

    }
}
