using System.ComponentModel.DataAnnotations;

namespace CineManagement.Modules.CustomerSupport;

public sealed class OllamaOptions
{
    public const string SectionName = "Ollama";

    public bool Enabled { get; set; } = true;
    public string BaseUrl { get; set; } = "http://127.0.0.1:11434/";
    public string Model { get; set; } = "qwen3:4b";
    public int TimeoutSeconds { get; set; } = 45;
    public bool Think { get; set; } = false;
}

public sealed record ChatRequest(
    [Required(ErrorMessage = "Vui lòng nhập câu hỏi.")]
    [StringLength(450, ErrorMessage = "Câu hỏi tối đa 450 ký tự.")]
    string Message,
    ChatContext? Context = null,
    [MaxLength(4)]
    ChatTurn[]? History = null,
    [MaxLength(8)]
    string[]? RecentMovies = null);

public sealed record ChatTurn(
    [Required, StringLength(280)] string Question,
    [Required, StringLength(340)] string Reply);

public sealed record ChatContext(
    string Intent = "unknown",
    bool FollowUp = false,
    string? Movie = null,
    string? Genre = null,
    string? Cinema = null,
    string? Date = null,
    string? AfterTime = null,
    string? MovieStatus = null,
    string? InsightType = null,
    string? Answer = null);

public sealed record ChatCard(
    string Title,
    string Subtitle,
    string Meta,
    string Url,
    string ActionLabel,
    string? Badge = null);

public sealed record ChatResponse(
    string Reply,
    ChatContext Context,
    IReadOnlyList<string> RecentMovies,
    IReadOnlyList<ChatCard> Cards,
    IReadOnlyList<string> QuickReplies,
    string PoweredBy);
