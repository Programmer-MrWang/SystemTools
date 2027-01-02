using System.Text.Json.Serialization;

namespace SystemTools.Rules;

public class UsingClassPlanRuleSettings
{
    [JsonPropertyName("includeTemporaryCopies")]
    public bool IncludeTemporaryCopies { get; set; }

    [JsonPropertyName("classPlanId")]
    public string ClassPlanId { get; set; } = string.Empty;
}
