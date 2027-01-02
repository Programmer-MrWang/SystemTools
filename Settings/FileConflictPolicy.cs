namespace SystemTools.Settings;

// The missing property in old workflows resolves to the first value.
public enum FileConflictPolicy
{
    Replace,
    Skip,
    KeepBoth,
    Fail
}
