using System.Collections.Concurrent;

namespace RemoteOps.Cloud;

/// <summary>agent 回答期间运维发的消息怎么处理（docs/adr/0016）。</summary>
public static class InputMode
{
    /// <summary>排队：这一轮答完后作为下一轮的提问发出。默认。</summary>
    public const string Queue = "queue";

    /// <summary>插话：agent 下一次调用模型前插进当前这一轮，让它马上调整方向。</summary>
    public const string Interject = "interject";

    public static bool IsValid(string? mode) => mode is Queue or Interject;
}

/// <summary>还没交给 agent 的一条消息，带着附件（docs/adr/0020）。</summary>
public sealed record PendingInput(string Id, string Text, int UserId, string Mode, DateTime At, Attachments Attachments)
{
    public PendingInput(string id, string text, int userId, string mode, DateTime at)
        : this(id, text, userId, mode, at, Attachments.None)
    {
    }
}

/// <summary>
/// 每个 case 的待发消息（docs/adr/0016）：agent 正在回答时运维发的消息先放在这里，
/// 插话在 agent 下一次调用模型前取走，排队的在这一轮结束后取走。只在内存里，云端重启会丢（和正在运行的轮次一样）。
/// </summary>
public sealed class CaseInbox
{
    /// <summary>一个 case 最多攒这么多条，防止误操作刷屏。</summary>
    public const int MaxPerCase = 10;

    private readonly ConcurrentDictionary<long, List<PendingInput>> _items = new();

    /// <summary>加一条；满了返回 null。</summary>
    public PendingInput? Add(long caseId, string text, int userId, string mode, Attachments? attachments = null)
    {
        List<PendingInput> list = _items.GetOrAdd(caseId, _ => new());
        lock (list)
        {
            if (list.Count >= MaxPerCase)
            {
                return null;
            }

            var input = new PendingInput(Guid.NewGuid().ToString("N")[..12], text, userId, mode, DateTime.UtcNow, attachments ?? Attachments.None);
            list.Add(input);
            return input;
        }
    }

    public IReadOnlyList<PendingInput> List(long caseId)
    {
        if (!_items.TryGetValue(caseId, out List<PendingInput>? list))
        {
            return Array.Empty<PendingInput>();
        }

        lock (list)
        {
            return list.ToArray();
        }
    }

    /// <summary>撤回一条还没交给 agent 的消息；已经交出去了返回 null。</summary>
    public PendingInput? Remove(long caseId, string id) => Take(caseId, p => p.Id == id).FirstOrDefault();

    /// <summary>把一条排队的消息改成插话；已经交出去了返回 false。</summary>
    public bool Interject(long caseId, string id)
    {
        if (!_items.TryGetValue(caseId, out List<PendingInput>? list))
        {
            return false;
        }

        lock (list)
        {
            int i = list.FindIndex(p => p.Id == id);
            if (i < 0)
            {
                return false;
            }

            list[i] = list[i] with { Mode = InputMode.Interject };
            return true;
        }
    }

    /// <summary>取走所有插话（按发送顺序）。</summary>
    public List<PendingInput> TakeInterjections(long caseId) => Take(caseId, p => p.Mode == InputMode.Interject);

    /// <summary>取走全部（这一轮结束时没来得及插进去的插话也在内）。</summary>
    public List<PendingInput> TakeAll(long caseId) => Take(caseId, _ => true);

    private List<PendingInput> Take(long caseId, Predicate<PendingInput> match)
    {
        if (!_items.TryGetValue(caseId, out List<PendingInput>? list))
        {
            return new();
        }

        lock (list)
        {
            List<PendingInput> taken = list.FindAll(match);
            list.RemoveAll(match);
            return taken;
        }
    }
}
