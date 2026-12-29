using NetworkManager.Core.Maintenance;

namespace NetworkManager;

// UI policy only. Address text, candidate lists and plaintext consent belong to one scope.
internal sealed record SyncDestination(string Address, bool Auto, bool Plain, bool Reset)
{
    internal static SyncDestination Load(DeviceSource? previous, Binding? previousBinding,
        DeviceSource? next, Binding? binding, string address, bool auto, bool plain)
    {
        bool reset = next == null || previous?.Scope != next.Scope || previousBinding?.Page != binding?.Page;
        if (reset) return new(binding?.Page ?? "", binding?.Auto ?? true, false, true);
        bool sameTarget = binding != null && address.Trim() == binding.Page;
        return new(address, sameTarget ? binding!.Auto : auto, plain, false);
    }

    internal static string Summary(DeviceSource source, GistLink? target, bool auto)
    {
        var choice = source.Input.Choice;
        string name = string.IsNullOrWhiteSpace(choice.Name) ? choice.Exit?.Node ?? "当前配置" : choice.Name;
        string destination = target == null ? "新建 Secret Gist" :
            $"更新 {target.Page.Split('/')[3]} 的 Gist（尾号 …{target.Id[^Math.Min(6, target.Id.Length)..]}）";
        return $"当前配置：{name}\n同步目标：{destination}\n规则更新后自动同步手机订阅：{(auto ? "开启" : "关闭")}";
    }
}
