using System.Collections.Generic;

namespace AuditManager;

/// <summary>
/// Back and forward through earlier views, like a web browser. Leaving a view for a new one puts it on the back stack and
/// forgets the forward one; going back puts the view being left on the forward stack, and going forward the reverse.
/// Only the newest <see cref="capacity"/> views are kept each way.
/// </summary>
public sealed class ViewHistory<T> where T : class
{
    private readonly int capacity;
    // The last item of each list is the nearest view that way
    private readonly List<T> back = new();
    private readonly List<T> forward = new();

    public ViewHistory(int capacity) => this.capacity = capacity;

    public bool CanGoBack => back.Count > 0;
    public bool CanGoForward => forward.Count > 0;
    public int BackCount => back.Count;
    public int ForwardCount => forward.Count;

    /// <summary>The view on screen is left for a new one: it can be gone back to, and what was ahead is gone.</summary>
    public void Leave(T current)
    {
        Push(back, current);
        forward.Clear();
    }

    /// <summary>The view to go back to, with <paramref name="current"/> kept to go forward to again; null when there is none.</summary>
    public T? Back(T current) => Move(back, forward, current);

    /// <summary>The view to go forward to, with <paramref name="current"/> kept to go back to again; null when there is none.</summary>
    public T? Forward(T current) => Move(forward, back, current);

    public void Clear()
    {
        back.Clear();
        forward.Clear();
    }

    private T? Move(List<T> from, List<T> to, T current)
    {
        if (from.Count == 0) return null;
        T target = from[^1];
        from.RemoveAt(from.Count - 1);
        Push(to, current);
        return target;
    }

    private void Push(List<T> list, T view)
    {
        list.Add(view);
        if (list.Count > capacity) list.RemoveAt(0);
    }
}
