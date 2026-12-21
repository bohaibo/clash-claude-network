namespace NetworkManager.Core;

public sealed class CatalogViewModel
{
    public sealed record Section(string Name, string Icon, string Groups, string Info);
    public static readonly Section[] Pages =
    [
        new("首页", "\uE80F", "", ""),
        new("一键配置", "\uE713", "CD", "使用虚构数据预览配置变化。不会读取真实订阅、连接服务或修改系统。"),
        new("网络环境", "\uE968", "EFGHO", "上次结果仅代表样例历史。当前网络、浏览器、虚拟网络、Claude 服务和账号均未验证。"),
        new("临时直连", "\uE8AB", "J", "每行填写一条规则。保存后，分组和开关会保留在 V2 演练目录，供一键配置预览使用。不会影响当前网络。"),
        new("多设备同步", "\uE772", "MN", "用样例预览导出与导入。Secret Gist 链接可匿名访问，请勿公开。此版本不读取凭据或联系远端服务。"),
        new("快照与恢复", "\uE81C", "I", "这里只使用合成数据。不会访问旧版快照、订阅或当前系统设置。真实恢复和配置仍然锁定。"),
        new("规则更新", "\uE895", "KL", "模拟规则审核、热重载和失败恢复。不会下载规则或注册任务。"),
        new("日志与验证", "\uE9D9", "BOP", "仅显示 V2 离线样例。诊断包只含固定字段，不包含原始日志，也不会自动上传。"),
        new("功能目录", "\uE8FD", "ABCDEFGHIJKLMNOPQ", "根据旧版功能清单整理。可按编号或名称查找，收录的条目不代表已经实现。"),
        new("使用说明", "\uE897", "AQ", "解压到独立可写目录，双击运行。使用 --menu 打开备用菜单。首页自检仅验证程序自身。未开放网络操作和软件更新。")
    ];

    private readonly IReadOnlyList<Entry> items = Catalog.Load();

    public IReadOnlyList<Entry> Filter(Section section, string text)
    {
        string term = text.Trim();
        return items.Where(x => section.Groups.Contains(x.Id[0]) &&
            (x.Id.Contains(term, StringComparison.OrdinalIgnoreCase) ||
             x.Title.Contains(term, StringComparison.OrdinalIgnoreCase))).ToArray();
    }
}
