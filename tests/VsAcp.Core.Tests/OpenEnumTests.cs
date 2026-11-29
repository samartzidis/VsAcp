using System.Text.Json;
using AcpProtocol;

namespace VsAcp.Core.Tests;

/// <summary>
/// The generated open enums (schema: listed values plus an "other" string, e.g. SessionConfigOptionCategory, whose
/// clients MUST handle unknown values gracefully): a listed value reads as itself, any other string as Unknown.
/// </summary>
public class OpenEnumTests
{
    static readonly JsonSerializerOptions Options = AcpJsonSerializerContext.Default.Options;

    static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Options)!;

    [Fact]
    public void A_listed_value_reads_as_itself_and_is_written_back_the_same()
    {
        Assert.Equal(SessionConfigOptionCategory.ThoughtLevel, Read<SessionConfigOptionCategory>("\"thought_level\""));
        Assert.Equal("\"model_config\"", JsonSerializer.Serialize(SessionConfigOptionCategory.ModelConfig, Options));
        Assert.Equal(CompactionStatus.InProgress, Read<CompactionStatus>("\"in_progress\""));
        Assert.Equal(NoticeSeverity.Warning, Read<NoticeSeverity>("\"warning\""));
    }

    [Fact]
    public void A_value_the_schema_does_not_list_reads_as_Unknown()
    {
        Assert.Equal(SessionConfigOptionCategory.Unknown, Read<SessionConfigOptionCategory>("\"speed\""));
        Assert.Equal(SessionConfigOptionCategory.Unknown, Read<SessionConfigOptionCategory>("\"_custom\""));
        Assert.Equal(CompactionStatus.Unknown, Read<CompactionStatus>("\"summarizing\""));
        Assert.Equal(NoticeSeverity.Unknown, Read<NoticeSeverity>("\"debug\""));
    }

    [Fact]
    public void A_whole_config_option_with_an_unknown_category_reads()
    {
        var option = Assert.IsType<SessionConfigOptionSelect>(Read<SessionConfigOption>(
            """{"type":"select","id":"fast","name":"Fast mode","category":"speed","currentValue":"off","options":[{"value":"off","name":"Off"}]}"""));

        Assert.Equal(SessionConfigOptionCategory.Unknown, option.Category);
        Assert.Equal("off", option.CurrentValue);
    }

    [Fact]
    public void A_value_that_is_not_a_string_is_still_an_error()
    {
        Assert.Throws<JsonException>(() => Read<SessionConfigOptionCategory>("3"));
    }

    [Fact]
    public void Unknown_cannot_be_written_because_its_value_was_not_kept()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize(SessionConfigOptionCategory.Unknown, Options));
    }
}
