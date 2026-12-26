using AiAndroid.Core;

internal static class ElementChecks
{
    public static void Archive(string root)
    {
        string folder = Path.Combine(root, "work", "archive022", Guid.NewGuid().ToString("N"));
        var d = new Device();
        string source = Path.Combine(folder, d.Id + ".avd");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(folder, d.Id + ".ini"), "config");
        File.WriteAllText(Path.Combine(source, "disk.img"), "fixture");
        string archive = DeviceArchive.Save(d, source, folder, "fixture", default);
        string copy = DeviceArchive.Extract(archive, folder);
        if (File.ReadAllText(Path.Combine(copy, "disk", d.Id + ".avd", "disk.img")) != "fixture") throw new Exception("disk");
        using (var zip = System.IO.Compression.ZipFile.Open(archive, System.IO.Compression.ZipArchiveMode.Update)) {
            var entry = zip.GetEntry("device.json")!;
            using var stream = entry.Open();
            stream.WriteByte(0);
        }
        try { DeviceArchive.Extract(archive, folder); throw new Exception("corrupt archive accepted"); }
        catch (InvalidDataException) { Console.WriteLine("Archive checks passed"); }
    }

    public static void Run()
    {
        const string xml = """
            <hierarchy rotation="0"><node class="List" bounds="[0,0][120,200]">
            <node text="设置" resource-id="item" clickable="true" bounds="[0,0][100,60]"/>
            <node text="设置" enabled="false" bounds="[0,60][100,120]"/>
            <node text="异常" bounds="[0,0][999999999999,10]"/>
            <node text="隐藏" visible-to-user="false" bounds="[0,0][12,13]"/>
            </node></hierarchy>
            """;
        const string json = """
            {"attributes":{"type":"Root"},"children":[{"attributes":{"type":"Switch","key":"wifi","text":"无线","bounds":"[12, 3][24, 18]","checkable":"true","checked":true,"clickable":true}}]}
            """;
        static void Reject(string code, Action action) {
            try { action(); } catch (AppFault e) when (e.Code == code) { return; }
            throw new Exception(code);
        }
        var a = ElementTree.Parse(xml, false, "android");
        if (a.Count != 5 || a[1].Parent != a[0].Ref || a[3].Visible || a[4].Visible) throw new Exception("XML");
        if (ElementTree.Resolve(a, "", "设置", "item", "") != a[1]) throw new Exception("selector");
        Reject("SELECTOR_AMBIGUOUS", () => ElementTree.Resolve(a, "", "设置", "", ""));
        Reject("ELEMENT_NOT_AVAILABLE", () => ElementTree.Resolve(a, a[2].Ref, "", "", ""));
        var rotated = ElementTree.Parse(xml.Replace("rotation=\"0\"", "rotation=\"1\""), false, "android");
        Reject("STALE_ELEMENT", () => ElementTree.Resolve(rotated, a[1].Ref, "", "", ""));
        var oh = ElementTree.Parse(json, true, "ohos");
        var target = ElementTree.Resolve(oh, oh[1].Ref, "无线", "wifi", "");
        if (target.Checked != true || !target.Clickable || target.Bounds[2] != 24) throw new Exception("JSON");
        Reject("TREE_UNAVAILABLE", () => ElementTree.Parse("{}", true, "ohos"));
        Console.WriteLine("Element checks passed");
    }
}
