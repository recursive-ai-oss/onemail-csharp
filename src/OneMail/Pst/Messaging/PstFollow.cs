using RecursiveAI.OneMail.Pst.Ndb;

namespace RecursiveAI.OneMail.Pst.Messaging;

/// <summary>
/// What the views of one writable store share. A commit frees the blocks of what it replaced or deleted and zeroes them, so an object read from an
/// earlier view must not go on reading through that view's block tree: it reads through the newest one, and only while its own blocks are still there.
/// </summary>
internal sealed class PstViewLink(NdbEditor editor)
{
    private NdbFile _file = null!;
    private long _generation;

    public NdbEditor Editor { get; } = editor;

    public PstNameMap Names { get; private set; } = PstNameMap.Empty;

    public bool Closed { get; set; }

    /// <summary>The newest view's file, or the editor's own reader when the editor has committed since that view was opened.</summary>
    public NdbFile File => _generation == Editor.Generation ? _file : Editor.Committed;

    public void Show(NdbFile file, PstNameMap names)
    {
        _file = file;
        _generation = Editor.Generation;
        Names = names;
    }
}

/// <summary>
/// Content that was not read before a commit replaced or deleted it. It has its own type so that code that does without an unreadable part
/// does not do without this one.
/// </summary>
internal sealed class PstContentGoneException(string message) : InvalidOperationException(message)
{
    /// <summary>True when an exception says the content can no longer be reached, as opposed to being damaged: it must reach the caller.</summary>
    public static bool Matches(Exception e) => e is PstContentGoneException or ObjectDisposedException;
}
