namespace HongguoClient.ViewModels;

/// <summary>播放台评论浮层的一条评论。当前为本地示例数据，后续可替换为弹幕/评论接口。</summary>
public sealed class CommentItem
{
    public CommentItem(string name, string text, string time)
    {
        Name = name;
        Text = text;
        Time = time;
        Avatar = string.IsNullOrWhiteSpace(name) ? "观" : name.Trim()[..1];
    }

    public string Name { get; }

    public string Text { get; }

    public string Time { get; }

    public string Avatar { get; }

    public override string ToString() => $"{Name}: {Text}";
}
