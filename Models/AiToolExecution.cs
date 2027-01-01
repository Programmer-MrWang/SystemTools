using System;

namespace SystemTools.Models;

// Stable values in AiConversations.json. Never persist arguments, profile data or provider error text.
public enum AiToolOutcome
{
    ProfileSaved = 1,
    ProfileRolledBack = 2,
    ProfileUncertain = 3,
    ProfileDenied = 4,
    ActionsCompleted = 5,
    ActionsPartial = 6,
    ActionsDenied = 7,
    ActionsUncertain = 8,
    ActionsFailed = 9
}

public sealed record AiToolExecution(Guid RequestId, DateTimeOffset Time, AiToolOutcome Outcome, bool IsRetry)
{
    internal static string Describe(AiToolOutcome outcome) => outcome switch
    {
        AiToolOutcome.ProfileSaved => "档案修改已保存",
        AiToolOutcome.ProfileRolledBack => "本次档案写入失败，已自动回滚",
        AiToolOutcome.ProfileUncertain => "档案写入和回滚均遇到异常，请立即核对档案",
        AiToolOutcome.ProfileDenied => "本次档案修改未获允许，未写入",
        AiToolOutcome.ActionsCompleted => "行动已执行",
        AiToolOutcome.ActionsPartial => "仅部分行动执行完成，请核对结果",
        AiToolOutcome.ActionsDenied => "行动未获允许，未执行",
        AiToolOutcome.ActionsUncertain => "行动已提交，执行结果待核对",
        AiToolOutcome.ActionsFailed => "没有行动报告执行完成，请核对结果",
        _ => "操作结果待核对"
    };

    internal string Format(Guid messageId)
    {
        var source = RequestId != messageId ? "已被替换的后续对话 · " : IsRetry ? "重发 · " : "";
        return $"{Time.ToLocalTime():yyyy-MM-dd HH:mm:ss}  {source}{Describe(Outcome)}";
    }
}
