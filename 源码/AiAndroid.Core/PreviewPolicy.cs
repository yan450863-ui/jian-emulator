namespace AiAndroid.Core;

public static class PreviewPolicy
{
    public static int FramesPerSecond(bool visible, bool minimized, bool active, TimeSpan idle) =>
        !visible || minimized ? 0 : !active || idle >= TimeSpan.FromSeconds(15) ? 2 : 30;
}
