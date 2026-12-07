using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AiAndroid.Core;

public readonly record struct ScreenPoint(double X, double Y);
public readonly record struct InputDisplay(int Width, int Height, int Rotation)
{
    public static InputDisplay Parse(string inputDump)
    {
        // Android's logical viewport is the coordinate space used by `input tap/swipe`.
        // wm size alone has no current rotation and may describe the physical screen.
        var match = Regex.Match(inputDump,
            @"Viewport INTERNAL: displayId=0,[^\r\n]*?orientation=(\d+), logicalFrame=\[0, 0, (\d+), (\d+)\][^\r\n]*?isActive=\[1\]");
        if (!match.Success || !int.TryParse(match.Groups[2].Value, out int width) ||
            !int.TryParse(match.Groups[3].Value, out int height) || width <= 0 || height <= 0)
            throw new AppFault("DISPLAY_NOT_READY", "无法确认当前屏幕坐标，请稍后重试。");
        return new(width, height, int.Parse(match.Groups[1].Value));
    }
}

public static class TouchMapping
{
    public static ScreenPoint? Normalize(double x, double y, double viewportWidth, double viewportHeight,
        int imageWidth, int imageHeight)
    {
        if (viewportWidth <= 0 || viewportHeight <= 0 || imageWidth <= 0 || imageHeight <= 0 ||
            !double.IsFinite(viewportWidth) || !double.IsFinite(viewportHeight) || !double.IsFinite(x) || !double.IsFinite(y)) return null;
        double scale = Math.Min(viewportWidth / imageWidth, viewportHeight / imageHeight);
        double left = (viewportWidth - imageWidth * scale) / 2;
        double top = (viewportHeight - imageHeight * scale) / 2;
        double nx = (x - left) / (imageWidth * scale), ny = (y - top) / (imageHeight * scale);
        return nx >= 0 && ny >= 0 && nx < 1 && ny < 1 ? new(nx, ny) : null;
    }

    public static JsonObject ToAndroid(JsonObject input, InputDisplay display, int imageWidth, int imageHeight,
        int? imageRotation)
    {
        if (display.Width <= 0 || display.Height <= 0 || imageWidth <= 0 || imageHeight <= 0 ||
            imageRotation.HasValue && imageRotation.Value != display.Rotation ||
            (imageWidth > imageHeight) != (display.Width > display.Height))
            throw new AppFault("DISPLAY_CHANGED", "画面已变化，请重试。");
        int Pixel(string name, int size)
        {
            double value = input[name]?.GetValue<double>() ?? double.NaN;
            if (!double.IsFinite(value) || value < 0 || value >= 1)
                throw new AppFault("INVALID_COORDINATES", "点击位置超出画面。");
            return Math.Min(size - 1, (int)(value * size));
        }
        var action = new JsonObject { ["kind"] = input["kind"]?.GetValue<string>() ?? "tap",
            ["x"] = Pixel("x", display.Width), ["y"] = Pixel("y", display.Height) };
        string kind = action["kind"]!.GetValue<string>();
        if (kind == "swipe") {
            action["endX"] = Pixel("endX", display.Width); action["endY"] = Pixel("endY", display.Height);
            action["durationMs"] = input["durationMs"]?.GetValue<int>() ?? 300;
        } else if (kind == "wheel") {
            action["kind"] = "swipe"; action["endX"] = action["x"]!.GetValue<int>();
            int delta = input["up"]?.GetValue<bool>() == true ? 330 : -330;
            action["endY"] = Math.Clamp(action["y"]!.GetValue<int>() + delta, 0, display.Height - 1);
            action["durationMs"] = 220;
        } else if (kind is not ("tap" or "longPress")) {
            throw new AppFault("UNKNOWN_ACTION", "未知触屏操作。");
        }
        return action;
    }
}
