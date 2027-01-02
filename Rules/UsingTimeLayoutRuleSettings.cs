using System.Text.Json.Serialization;

namespace SystemTools.Rules;

public class UsingTimeLayoutRuleSettings
{
    [JsonPropertyName("includeTemporaryCopies")]
    public bool IncludeTemporaryCopies { get; set; }

    [JsonPropertyName("timeLayoutId")]
    public string TimeLayoutId { get; set; } = string.Empty;
}
