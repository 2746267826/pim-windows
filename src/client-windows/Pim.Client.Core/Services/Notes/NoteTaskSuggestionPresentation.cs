using Pim.Client.Core.Contract;

namespace Pim.Client.Core.Services.Notes;

public static class NoteTaskSuggestionPresentation
{
    public static string KindLabel(NoteTaskSuggestionKindDto kind)
        => kind == NoteTaskSuggestionKindDto.Event ? "日程" : "任务";

    public static string StatusLabel(NoteTaskSuggestionDto suggestion)
        => suggestion.Status switch
        {
            NoteTaskSuggestionStatusDto.Confirmed =>
                suggestion.Kind == NoteTaskSuggestionKindDto.Event ? "已创建日程" : "已创建任务",
            NoteTaskSuggestionStatusDto.Dismissed => "已放弃",
            NoteTaskSuggestionStatusDto.Draft => "待确认",
            _ => suggestion.Status.ToString(),
        };

    public static string ReceiptSummary(NoteTaskSuggestionDto suggestion)
    {
        if (suggestion.Status != NoteTaskSuggestionStatusDto.Confirmed)
            return StatusLabel(suggestion);

        return suggestion.Kind == NoteTaskSuggestionKindDto.Event
            ? "日程已创建并完成服务器核实。"
            : "任务已创建并完成服务器核实。";
    }

    public static string Detail(NoteTaskSuggestionDto suggestion)
    {
        var parts = new List<string>
        {
            KindLabel(suggestion.Kind),
            $"优先级 {suggestion.Priority}",
        };

        if (suggestion.Kind == NoteTaskSuggestionKindDto.Event)
        {
            parts.Add(NoteTaskSuggestionEventTime.FormatRange(
                suggestion.Start,
                suggestion.End,
                suggestion.TimeZoneId));
        }

        return string.Join(" · ", parts);
    }
}
