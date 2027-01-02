using System;
using SystemTools.Rules;

namespace SystemTools;

public partial class Plugin
{
    private static bool HandleProcessRunningRule(object? settings)
    {
        if (settings is not ProcessRunningRuleSettings ruleSettings ||
            string.IsNullOrWhiteSpace(ruleSettings.ProcessName))
        {
            return false;
        }

        var processName = ruleSettings.ProcessName.Trim();
        if (processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            processName = processName[..^4];
        }

        try
        {
            if (string.IsNullOrWhiteSpace(processName)) return false;
            var processes = System.Diagnostics.Process.GetProcessesByName(processName);
            try { return processes.Length > 0; }
            finally { foreach (var process in processes) process.Dispose(); }
        }
        catch
        {
            return false;
        }
    }
}
