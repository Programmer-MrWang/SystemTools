using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SystemTools.ConfigHandlers;

/// <summary>
/// 悬浮窗配置方案，仅保存悬浮窗按钮布局以及按钮/行规则集。
/// 注意：外观、位置、层级、显示状态和整窗规则集是全局设置，不随方案切换。
/// </summary>
public partial class FloatingWindowProfile : ObservableObject
{
    [ObservableProperty]
    [JsonPropertyName("name")]
    private string _name = "Default";

    [ObservableProperty]
    [JsonPropertyName("floatingWindowHorizontal")]
    private bool _floatingWindowHorizontal;

    private List<string> _floatingWindowButtonOrder = new();

    [JsonPropertyName("floatingWindowButtonOrder")]
    public List<string> FloatingWindowButtonOrder
    {
        get => _floatingWindowButtonOrder;
        set => _floatingWindowButtonOrder = value ?? new();
    }

    private List<List<string>> _floatingWindowButtonRows = new();

    [JsonPropertyName("floatingWindowButtonRows")]
    public List<List<string>> FloatingWindowButtonRows
    {
        get => _floatingWindowButtonRows;
        set
        {
            _floatingWindowButtonRows = value ?? [];
            for (var i = 0; i < _floatingWindowButtonRows.Count; i++) _floatingWindowButtonRows[i] ??= [];
        }
    }

    private Dictionary<string, ButtonRulesetConfig> _floatingWindowButtonRulesets = new();

    [JsonPropertyName("floatingWindowButtonRulesets")]
    public Dictionary<string, ButtonRulesetConfig> FloatingWindowButtonRulesets
    {
        get => _floatingWindowButtonRulesets;
        set
        {
            _floatingWindowButtonRulesets = value ?? new();
            foreach (var id in _floatingWindowButtonRulesets.Keys) _floatingWindowButtonRulesets[id] ??= new();
        }
    }

    private List<RowRulesetConfig> _floatingWindowRowRulesets = new();

    [JsonPropertyName("floatingWindowRowRulesets")]
    public List<RowRulesetConfig> FloatingWindowRowRulesets
    {
        get => _floatingWindowRowRulesets;
        set
        {
            _floatingWindowRowRulesets = value ?? [];
            for (var i = 0; i < _floatingWindowRowRulesets.Count; i++) _floatingWindowRowRulesets[i] ??= new();
        }
    }

    /// <summary>
    /// 清理不存在的按钮ID，返回是否有变更
    /// </summary>
    public bool PruneInvalidButtonIds(IEnumerable<string> validButtonIds)
    {
        var validSet = validButtonIds.ToHashSet();
        var changed = false;

        var newOrder = FloatingWindowButtonOrder.Where(id => validSet.Contains(id)).ToList();
        if (newOrder.Count != FloatingWindowButtonOrder.Count)
        {
            FloatingWindowButtonOrder = newOrder;
            changed = true;
        }

        var newRows = FloatingWindowButtonRows
            .Select(row => row.Where(id => validSet.Contains(id)).ToList())
            .ToList();
        if (newRows.Count != FloatingWindowButtonRows.Count ||
            newRows.Zip(FloatingWindowButtonRows, (a, b) => a.SequenceEqual(b)).Any(x => !x))
        {
            FloatingWindowButtonRows = newRows;
            changed = true;
        }

        var invalidButtonConfigs = FloatingWindowButtonRulesets.Keys.Where(id => !validSet.Contains(id)).ToList();
        foreach (var id in invalidButtonConfigs)
        {
            FloatingWindowButtonRulesets.Remove(id);
            changed = true;
        }

        return changed;
    }
}
