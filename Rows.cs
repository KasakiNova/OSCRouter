using System.ComponentModel;
using Microsoft.UI.Xaml.Media;

namespace OscRouter;

sealed partial class PortItem(Input input) : INotifyPropertyChanged
{
    public Input Input => input;
    public int Port => input.Port;
    public string Scope => input.Lan ? "局域网" : "仅本机";
    public string Status { get; private set; } = "";
    public string? Error { get; private set; }
    public string? Detail { get; private set; }
    public Brush? StatusBrush { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;

    public void Update(string? error, string? warning, bool conflict, Brush caution, Brush muted)
    {
        string status = error != null ? "失败" : conflict ? "冲突" : warning != null ? "仅 IPv4" : input.ForwardToMain ? "" : "仅复制";
        var color = error != null || conflict || warning != null ? caution : muted;
        if (Status == status && Detail == (error ?? warning) && Error == error && StatusBrush == color) return;
        Status = status;
        Error = error;
        Detail = error ?? warning;
        StatusBrush = color;
        PropertyChanged?.Invoke(this, new(string.Empty));
    }

    public override string ToString()
    {
        var status = string.IsNullOrEmpty(Status) ? "转发" : Status;
        return $"端口 {Port}（{Scope}，{status}）";
    }
}
sealed partial record RuleItem(Rule Rule)
{
    public string Scope => Rule.InputPort == 0 ? "全部端口" : Rule.InputPort.ToString();
    public string Mode => Rule.Mode.ToString();
    public string Path => Rule.Path;
    public string Output => Rule.Output.ToString();

    public override string ToString()
    {
        var path = string.IsNullOrEmpty(Path) ? "未指定路径" : Path;
        return $"规则 {Scope}：{path} → {Output}（{Mode}）";
    }
}
sealed partial record TrustItem(string Path, int Port)
{
    public override string ToString()
    {
        var path = string.IsNullOrEmpty(Path) ? "未指定路径" : Path;
        return $"信任路径：{path}（端口 {Port}）";
    }
}

sealed partial class PathRow : INotifyPropertyChanged
{
    static readonly PropertyChangedEventArgs PathChanged = new(nameof(Path)), ValueChanged = new(nameof(Value)), CountChanged = new(nameof(Count)),
        LastChanged = new(nameof(LastText)), StateChanged = new(nameof(State)), ColorChanged = new(nameof(Color));
    Reading data;
    public bool CanTrust => !data.MultipleSenders || data.Shared;
    public string Path => data.Path;
    public string Value => data.Value;
    public long Count => data.Count;
    public string LastText => data.Last.ToString("HH:mm:ss.fff");
    public string State { get; private set; } = "";
    public Brush? Color { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;

    public void Update(Reading item, string state, Brush color)
    {
        bool replaced = data.Path != item.Path;
        bool changed = replaced || data.Count != item.Count || data.LastTick != item.LastTick;
        bool stateChanged = replaced || State != state, colorChanged = Color != color;
        data = item;
        State = state;
        Color = color;
        if (PropertyChanged is not { } notify) return;
        if (replaced) notify(this, PathChanged);
        if (changed)
        {
            notify(this, CountChanged);
            notify(this, LastChanged);
            notify(this, ValueChanged);
        }
        if (stateChanged) notify(this, StateChanged);
        if (colorChanged) notify(this, ColorChanged);
    }

    public override string ToString()
    {
        var path = string.IsNullOrEmpty(Path) ? "未指定路径" : Path;
        var value = string.IsNullOrEmpty(Value) ? "空" : Value;
        var state = string.IsNullOrEmpty(State) ? "未知" : State;
        return $"路径 {path}（值：{value}，状态：{state}）";
    }
}
