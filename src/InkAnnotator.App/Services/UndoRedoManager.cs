using System.Windows.Ink;
using InkAnnotator.App.ViewModels;

namespace InkAnnotator.App.Services;

/// <summary>一步可撤销的操作。撤销和重做必须落在同一页上，撤销后才能把视图跳回去。</summary>
public interface IUndoableEdit
{
    PageViewModel Page { get; }
    void Undo();
    void Redo();
}

/// <summary>一次墨迹变更：某页上加了哪些笔、删了哪些笔。</summary>
public sealed class InkEdit : IUndoableEdit
{
    public InkEdit(PageViewModel page, StrokeCollection added, StrokeCollection removed)
    {
        Page = page;
        Added = added;
        Removed = removed;
    }

    public PageViewModel Page { get; }
    public StrokeCollection Added { get; }
    public StrokeCollection Removed { get; }

    public bool IsNoop => Added.Count == 0 && Removed.Count == 0;

    public void Undo()
    {
        foreach (var s in Added) Page.Strokes.Remove(s);
        foreach (var s in Removed) Page.Strokes.Add(s);
    }

    public void Redo()
    {
        foreach (var s in Removed) Page.Strokes.Remove(s);
        foreach (var s in Added) Page.Strokes.Add(s);
    }
}

/// <summary>
/// 通用动作型编辑：文字批注框和图章的增删、移动、改字都走这里。
/// 直接存两个闭包，比为每种属性各写一个 Edit 类省事得多，
/// 代价是调用方必须保证闭包里捕获的是"值"而不是会继续变化的引用。
/// </summary>
public sealed class ActionEdit : IUndoableEdit
{
    private readonly Action _undo;
    private readonly Action _redo;

    public ActionEdit(PageViewModel page, Action undo, Action redo, string description = "")
    {
        Page = page;
        _undo = undo;
        _redo = redo;
        Description = description;
    }

    public PageViewModel Page { get; }
    public string Description { get; }

    public void Undo() => _undo();
    public void Redo() => _redo();
}

/// <summary>
/// 撤销栈。
/// 关键点：回放时必须置位 <see cref="IsRestoring"/>，否则会把自己的回放动作再次记进栈里。
/// 由管理器统一置位，具体 Edit 不用各自操心。
/// </summary>
public sealed class UndoRedoManager
{
    private readonly Stack<IUndoableEdit> _undo = new();
    private readonly Stack<IUndoableEdit> _redo = new();
    private const int MaxDepth = 500;

    public bool IsRestoring { get; private set; }

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    public event EventHandler? StateChanged;

    public void Record(IUndoableEdit edit)
    {
        if (IsRestoring) return;
        if (edit is InkEdit ink && ink.IsNoop) return;

        _undo.Push(edit);
        if (_undo.Count > MaxDepth)
        {
            // Stack 没法从底部弹，重建一次
            var kept = _undo.Take(MaxDepth).Reverse().ToList();
            _undo.Clear();
            foreach (var e in kept) _undo.Push(e);
        }

        _redo.Clear();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public PageViewModel? Undo()
    {
        if (_undo.Count == 0) return null;
        var edit = _undo.Pop();

        IsRestoring = true;
        try { edit.Undo(); }
        finally { IsRestoring = false; }

        _redo.Push(edit);
        edit.Page.RaiseInkStateChanged();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return edit.Page;
    }

    public PageViewModel? Redo()
    {
        if (_redo.Count == 0) return null;
        var edit = _redo.Pop();

        IsRestoring = true;
        try { edit.Redo(); }
        finally { IsRestoring = false; }

        _undo.Push(edit);
        edit.Page.RaiseInkStateChanged();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return edit.Page;
    }

    public void Clear()
    {
        _undo.Clear();
        _redo.Clear();
        StateChanged?.Invoke(this, EventArgs.Empty);
    }
}
