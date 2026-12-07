using AiAndroid.Core;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class TouchChecks
{
    public static void Run(string root)
    {
        var results = new List<object>();
        var portrait = InputDisplay.Parse("Viewport INTERNAL: displayId=0, uniqueId=local:1, port=0, orientation=0, logicalFrame=[0, 0, 1080, 2400], physicalFrame=[0, 0, 1220, 2711], deviceSize=[1220, 2712], isActive=[1]");
        void Check(string name, Action action) { action(); results.Add(new { name, passed = true }); }
        static void Require(bool condition) { if (!condition) throw new Exception("触屏坐标验收失败。"); }
        static void Reject(string code, Action action) {
            try { action(); } catch (AppFault ex) when (ex.Code == code) { return; }
            throw new Exception("未拒绝错误坐标：" + code);
        }
        JsonObject Map(double x, double y, string kind = "tap", InputDisplay? target = null, int w = 720, int h = 1600, int? rotation = 0) =>
            TouchMapping.ToAndroid(new() { ["kind"] = kind, ["x"] = x, ["y"] = y }, target ?? portrait, w, h, rotation);
        Check("1220×2712物理屏幕按1080×2400逻辑坐标点击中心及右下", () => {
            var center = Map(.5, .5); var edge = Map(.9, .9);
            Require(portrait.Width == 1080 && portrait.Height == 2400 &&
                center["x"]!.GetValue<int>() == 540 && center["y"]!.GetValue<int>() == 1200 &&
                edge["x"]!.GetValue<int>() == 972 && edge["y"]!.GetValue<int>() == 2160);
        });
        Check("窗口缩放与两侧留白", () => {
            var small = TouchMapping.Normalize(300, 300, 600, 600, 720, 1600);
            var large = TouchMapping.Normalize(450, 450, 900, 900, 720, 1600);
            Require(small == new ScreenPoint(.5, .5) && large == small &&
                TouchMapping.Normalize(100, 300, 600, 600, 720, 1600) == null);
        });
        Check("横屏上下留白与四个旋转方向", () => {
            Require(TouchMapping.Normalize(300, 400, 600, 800, 720, 324) == new ScreenPoint(.5, .5));
            Require(TouchMapping.Normalize(300, 100, 600, 800, 720, 324) == null);
            for (int rotation = 0; rotation < 4; rotation++) {
                bool landscape = rotation % 2 != 0;
                var mapped = Map(.25, .75, target: new(landscape ? 2400 : 1080, landscape ? 1080 : 2400, rotation),
                    w: landscape ? 720 : 324, h: landscape ? 324 : 720, rotation: rotation);
                Require(mapped["x"]!.GetValue<int>() == (landscape ? 600 : 270) && mapped["y"]!.GetValue<int>() == (landscape ? 810 : 1800));
            }
        });
        Check("滑动两端与长按统一映射", () => {
            var swipe = TouchMapping.ToAndroid(new() { ["kind"] = "swipe", ["x"] = .25, ["y"] = .75,
                ["endX"] = .75, ["endY"] = .25, ["durationMs"] = 350 }, portrait, 720, 1600, 0);
            Require(swipe["x"]!.GetValue<int>() == 270 && swipe["y"]!.GetValue<int>() == 1800 &&
                swipe["endX"]!.GetValue<int>() == 810 && swipe["endY"]!.GetValue<int>() == 600 &&
                swipe["durationMs"]!.GetValue<int>() == 350 && Map(.5, .5, "longPress")["y"]!.GetValue<int>() == 1200);
        });
        Check("滚轮使用逻辑高度并限制到屏幕边界", () => {
            var up = TouchMapping.ToAndroid(new() { ["kind"] = "wheel", ["x"] = .5, ["y"] = .9, ["up"] = true }, portrait, 720, 1600, 0);
            var down = Map(.5, .1, "wheel");
            Require(up["kind"]!.GetValue<string>() == "swipe" && up["y"]!.GetValue<int>() == 2160 &&
                up["endY"]!.GetValue<int>() == 2399 && down["endY"]!.GetValue<int>() == 0);
        });
        Check("旋转期间拒绝旧画面坐标", () => {
            Reject("DISPLAY_CHANGED", () => Map(.5, .5, target: new(2400, 1080, 1)));
            Reject("DISPLAY_CHANGED", () => Map(.5, .5, target: new(1080, 2400, 2)));
        });
        Check("边界与未知屏幕不回退到实例配置", () => {
            Reject("INVALID_COORDINATES", () => Map(1, .5));
            Reject("INVALID_COORDINATES", () => Map(double.NaN, .5));
            Reject("DISPLAY_NOT_READY", () => InputDisplay.Parse("Viewport INTERNAL: displayId=-1, orientation=0, logicalFrame=[0, 0, 0, 0], isActive=[0]"));
            Require(TouchMapping.Normalize(0, 0, 0, 0, 720, 1600) == null);
        });
        var report = new { version = "0.1.7", date = "2026-12-06", passed = true, checks = results };
        JsonDefaults.WriteAtomic(Path.Combine(root, "验收资料", "触屏坐标验收-0.1.7.json"), report);
        Console.WriteLine(JsonSerializer.Serialize(report, JsonDefaults.Options));
    }
}
