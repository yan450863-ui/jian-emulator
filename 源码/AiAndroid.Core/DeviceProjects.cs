namespace AiAndroid.Core;

public sealed partial class DeviceManager
{
    private static bool SameProject(Device d, string name) =>
        ProjectIdentity.Normalize(d.ProjectName).Equals(name, StringComparison.OrdinalIgnoreCase);

    // Aliases identify the whole project, including versions created before the alias was added.
    private Device[] ProjectDevices(string name)
    {
        var keys = devices.Where(x => ProjectIdentity.Matches(x, name)).Select(x => ProjectIdentity.Normalize(x.ProjectName))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (keys.Length > 1) throw new AppFault("PROJECT_AMBIGUOUS", "别名对应多个项目，请在 AI 设置中检查项目名。");
        return keys.Length == 0 ? [] : devices.Where(x => SameProject(x, keys[0])).ToArray();
    }

    private void EnsureDefaults(Device? preferred = null)
    {
        foreach (var group in devices.Where(x => x.ProjectName.Length > 0)
            .GroupBy(x => ProjectIdentity.Normalize(x.ProjectName), StringComparer.OrdinalIgnoreCase)) {
            var selected = preferred != null && group.Contains(preferred) ? preferred : group.FirstOrDefault(x => x.ProjectDefault) ?? group.First();
            foreach (var device in group) device.ProjectDefault = device == selected;
        }
    }

    private static Device? SelectVersion(Device[] group, string? osVersion)
    {
        if (osVersion is not (null or Device.Android or Device.Harmony))
            throw new AppFault("UNKNOWN_VERSION", "请选择 Android 15 或 OpenHarmony 7.0。");
        var matches = group.Where(x => osVersion == null ? x.ProjectDefault : x.OsVersion == osVersion).ToArray();
        if (matches.Length > 1 || matches.Length == 1 && group.Count(x => x.OsVersion == matches[0].OsVersion) > 1)
            throw new AppFault("PROJECT_AMBIGUOUS", "同项目同版本存在多台设备，请检查 AI 设置。");
        return matches.SingleOrDefault();
    }

    public Device FindProject(string projectName, string? osVersion = null)
    {
        string project = ProjectIdentity.Normalize(projectName);
        if (project.Length == 0) throw new AppFault("PROJECT_REQUIRED", "请指定项目名称。");
        lock (sync) {
            var group = ProjectDevices(project);
            return SelectVersion(group, osVersion) ?? throw (group.Length == 0
                ? new AppFault("PROJECT_NOT_BOUND", $"未找到项目“{project}”，请先查看实例列表。")
                : new AppFault("PROJECT_VERSION_NOT_BOUND", $"项目“{project}”没有绑定 {osVersion}，请先查看实例列表。"));
        }
    }
}
