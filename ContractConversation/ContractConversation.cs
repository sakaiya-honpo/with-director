using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using SI.Bindable;
using UnityEngine.UIElements;

namespace WithDirectorFM;

// Only the visible player meeting can supply a reply. This bridge invokes the same button as a click in FM.
internal static class ContractConversation
{
    const string PanelName = "PlayerAndAgentMeetingDynamicCard";
    const string SummaryName = "MeetingSummarySwitch";
    const string RepliesName = "NewsResponseOptionalButtons";

    static readonly Dictionary<string, string> KnownReplies = new()
    {
        ["keep_contract"] = "契約が満了するまでに、たくさんの時間が残っている。現時点で新しい契約に関して話す必要はないだろう",
        ["no_wage_room"] = "残念だが、とにかくこのクラブにはこれ以上の条件を提示する余裕はない",
        ["talk_soon"] = "慎重に考えてみると、正当な要求にみえる。近いうちに話し合いを始めるつもりだ",
    };

    // the same replies in a game shown in English
    static readonly Dictionary<string, string> EnglishReplies = new()
    {
        ["keep_contract"] = "You have plenty of time remaining on your current deal so there will be no talk of a new one right now.",
        ["no_wage_room"] = "I'm afraid the club simply can't afford to offer you a better deal right now.",
        ["talk_soon"] = "On reflection, that seems a fair request. We'll kick off talks in the near future.",
    };

    internal sealed record Snapshot(string status, string[] choices, string[] text);
    sealed record Choice(string Key, string Text, SIButton Control);
    sealed record Meeting(bool Open, bool Matches, List<Choice> Choices);

    static string Normalize(string text)
        => Regex.Replace(Regex.Replace(text ?? "", "<[^>]*>", ""), @"[\s\p{Cf}]+", "");

    static IEnumerable<VisualElement> VisibleTree(VisualElement element)
    {
        if (element == null || !element.visible || element.resolvedStyle.display == DisplayStyle.None
            || element.resolvedStyle.visibility != Visibility.Visible) yield break;
        yield return element;
        for (int i = 0; i < element.hierarchy.childCount; i++)
            foreach (var child in VisibleTree(element.hierarchy.ElementAt(i))) yield return child;
    }

    static Meeting ReadMeeting(string player)
    {
        string expected = Normalize(player);
        bool open = false;
        var matches = new List<List<Choice>>();
        foreach (var obj in UnityEngine.Object.FindObjectsOfType(Il2CppInterop.Runtime.Il2CppType.Of<UIDocument>()))
        {
            var root = obj.TryCast<UIDocument>()?.rootVisualElement;
            foreach (var panel in VisibleTree(root).Where(node => node.name == PanelName))
            {
                var summary = VisibleTree(panel).Where(node => node.name == SummaryName).Take(2).ToList();
                if (summary.Count != 1) continue;
                open = true;
                if (!VisibleTree(summary[0]).Any(node => Normalize(node.TryCast<TextElement>()?.text) == expected)) continue;
                var replies = VisibleTree(panel).Where(node => node.name == RepliesName).Take(2).ToList();
                if (replies.Count != 1) continue;
                var choices = new List<Choice>();
                foreach (var node in VisibleTree(replies[0]))
                {
                    if (node.TryCast<TextElement>()?.text is not string label) continue;
                    string key = KnownReplies.Concat(EnglishReplies).FirstOrDefault(reply => Normalize(reply.Value) == Normalize(label)).Key;
                    if (key == null) continue;
                    for (var parent = node.parent; parent != null && parent.Pointer != replies[0].Pointer; parent = parent.parent)
                    {
                        if (parent.TryCast<SIButton>() is not { enabledInHierarchy: true, CanSubmit: true } button) continue;
                        if (!choices.Any(choice => choice.Key == key && choice.Control.Pointer == button.Pointer))
                            choices.Add(new Choice(key, KnownReplies[key], button));
                        break;
                    }
                }
                matches.Add(choices);
            }
        }
        return new Meeting(open, matches.Count == 1, matches.Count == 1 ? matches[0] : new());
    }

    internal static async Task<Snapshot> Run(string player, string choice = null)
    {
        if (string.IsNullOrWhiteSpace(player) || choice != null && !KnownReplies.ContainsKey(choice))
            return new Snapshot("invalid", Array.Empty<string>(), Array.Empty<string>());
        var result = new TaskCompletionSource<Snapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        ContractConversationLoop.MainThread.Enqueue(() =>
        {
            if (result.Task.IsCompleted) return;
            try
            {
                var meeting = ReadMeeting(player);
                var buttons = meeting.Choices.GroupBy(item => item.Control.Pointer).Where(group => group.Count() == 1)
                    .Select(group => group.Single());
                var unique = buttons.GroupBy(item => item.Key).Where(group => group.Count() == 1)
                    .Select(group => group.Single()).ToList();
                string status = !meeting.Matches ? meeting.Open ? "other_meeting" : "closed" : "open";
                if (choice != null && status == "open")
                {
                    if (unique.FirstOrDefault(item => item.Key == choice) is { } reply)
                    {
                        reply.Control.SimulateButtonClick(false);
                        status = "clicked";
                    }
                    else status = "choice_unavailable";
                }
                result.TrySetResult(new Snapshot(status, unique.Select(item => item.Key).ToArray(),
                    unique.Select(item => item.Text).ToArray()));
            }
            catch (Exception error)
            {
                ContractConversationPlugin.Logger.LogWarning($"contract conversation: {error.Message}");
                result.TrySetResult(new Snapshot("error", Array.Empty<string>(), Array.Empty<string>()));
            }
        });
        if (await Task.WhenAny(result.Task, Task.Delay(2500)) != result.Task)
            result.TrySetResult(new Snapshot("timeout", Array.Empty<string>(), Array.Empty<string>()));
        return await result.Task;
    }
}
