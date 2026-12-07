using System.Text;

namespace AiAndroid.Core;

public static class ProjectIdentity
{
    public static string Normalize(string value)
    {
        string name = value.Trim().Normalize(NormalizationForm.FormKC);
        if (name.Length > 100 || name.Any(char.IsControl))
            throw new AppFault("INVALID_PROJECT_NAME", "项目名称最长 100 个字符，不能包含控制字符。");
        return name;
    }

    public static bool Matches(Device device, string projectName) =>
        new[] { device.ProjectName }.Concat(device.ProjectAliases ?? [])
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Any(name => string.Equals(Normalize(name), Normalize(projectName), StringComparison.OrdinalIgnoreCase));

    public static string NormalizePurpose(string value, bool required = false)
    {
        string purpose = value.Trim();
        if (required && purpose.Length == 0)
            throw new AppFault("PURPOSE_REQUIRED", "新建测试机必须写明用途，例如：应用安装与功能回归测试。请先按项目查找已有实例。");
        if (purpose.Length > 200 || purpose.Any(char.IsControl))
            throw new AppFault("INVALID_PURPOSE", "用途最长 200 个字符，不能包含控制字符。");
        return purpose;
    }
}
