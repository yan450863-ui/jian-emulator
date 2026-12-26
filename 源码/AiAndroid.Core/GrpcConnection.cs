using Android.Emulation.Control;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using System.Runtime.CompilerServices;

namespace AiAndroid.Core;

public sealed class GrpcConnection : IDisposable
{
    private readonly GrpcChannel channel;
    public EmulatorController.EmulatorControllerClient Controller { get; }
    public SnapshotService.SnapshotServiceClient Snapshots { get; }
    private readonly Metadata headers;

    public GrpcConnection(int port, string token)
    {
        channel = GrpcChannel.ForAddress($"http://127.0.0.1:{port}", new GrpcChannelOptions {
            HttpHandler = new SocketsHttpHandler { UseProxy = false },
            MaxReceiveMessageSize = 32 * 1024 * 1024, MaxSendMessageSize = 4 * 1024 * 1024 });
        headers = new Metadata { { "authorization", "Bearer " + token } };
        Controller = new(channel); Snapshots = new(channel);
    }
    public CallOptions Options(int seconds = 30, CancellationToken ct = default) =>
        new(headers, DateTime.UtcNow.AddSeconds(seconds), ct);
    public async Task StatusAsync(CancellationToken ct = default, int seconds = 5) =>
        await Controller.getStatusAsync(new Empty(), Options(seconds, ct));
    public async Task<byte[]> ScreenshotAsync(CancellationToken ct = default, int seconds = 15)
    {
        var image = await Controller.getScreenshotAsync(new ImageFormat { Format = ImageFormat.Types.ImgFormat.Png }, Options(seconds, ct));
        if (image.Image_.IsEmpty) throw new AppFault("DISPLAY_NOT_READY", "安卓画面尚未就绪，请稍后重试。");
        return image.Image_.ToByteArray();
    }
    public async IAsyncEnumerable<Image> FramesAsync(int width, int height, [EnumeratorCancellation] CancellationToken ct)
    {
        using var stream = Controller.streamScreenshot(new ImageFormat {
            Format = ImageFormat.Types.ImgFormat.Rgb888, Width = (uint)width, Height = (uint)height }, headers, cancellationToken: ct);
        await foreach (var frame in stream.ResponseStream.ReadAllAsync(ct)) yield return frame;
    }
    public async Task<Image> PreviewAsync(int width, int height, CancellationToken ct) =>
        await Controller.getScreenshotAsync(new ImageFormat {
            Format = ImageFormat.Types.ImgFormat.Rgb888, Width = (uint)width, Height = (uint)height }, Options(5, ct));
    public async Task ShutdownAsync() => await Controller.setVmStateAsync(new VmRunState {
        State = VmRunState.Types.RunState.Shutdown }, Options(2));
    public async Task SaveAsync(string name, CancellationToken ct)
    {
        var result = await Snapshots.SaveSnapshotAsync(new SnapshotPackage { SnapshotId = name }, Options(60, ct));
        if (!result.Success) throw new AppFault("SNAPSHOT_SAVE_FAILED", result.Err.ToStringUtf8());
    }
    public async Task DeleteAsync(string name, CancellationToken ct)
    {
        var result = await Snapshots.DeleteSnapshotAsync(new SnapshotPackage { SnapshotId = name }, Options(4, ct));
        if (!result.Success) throw new AppFault("SNAPSHOT_CLEANUP_FAILED", result.Err.ToStringUtf8());
    }
    public async Task ClipboardAsync(string text, CancellationToken ct) => await Controller.setClipboardAsync(new ClipData { Text = text }, Options(5, ct));
    public async Task RotateAsync(int quarterTurns, CancellationToken ct) => await Controller.setPhysicalModelAsync(new PhysicalModelValue {
        Target = PhysicalModelValue.Types.PhysicalType.Rotation,
        Value = new ParameterValue { Data = { 0, 0, quarterTurns * 90 } },
        Interpolation = PhysicalModelValue.Types.Interpolation.Step }, Options(5, ct));
    public void Dispose() => channel.Dispose();
}
