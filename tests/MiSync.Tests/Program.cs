using MiSync.Tests;
using MiSync.Core.Cloud;

if (args is ["--measure", var count])
{
    await SyncProbe.RunAsync(int.Parse(count));
    return;
}

if (args is ["--check-sidebar"])
{
    SidebarCheck.Run();
    return;
}

if (args is ["--mount-test"])
{
    await CloudFilesTests.RunAsync();
    await MountedDriveTests.RunAsync();
    Console.WriteLine("Cloud Files tests passed.");
    return;
}

if (args is ["--check-qr"])
{
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    bool loaded = false;
    try
    {
        using var drive = await XiaomiDrive.SignInAsync(bytes =>
        {
            Console.WriteLine($"Received login PNG ({bytes.Length} bytes).");
            loaded = true;
            cts.Cancel();
        }, cts.Token);
    }
    catch (OperationCanceledException) when (loaded) { return; }
    throw new Exception("QR code unavailable.");
}

await SyncTests.RunAsync();
Console.WriteLine("Sync tests passed.");
await TransferTests.RunAsync();
Console.WriteLine("Transfer tests passed.");
await RunnerTests.RunAsync();
Console.WriteLine("Runner tests passed.");
await LoginTests.RunAsync();
Console.WriteLine("Login tests passed.");
await ChangeFeedTests.RunAsync();
Console.WriteLine("Cloud change feed tests passed.");
