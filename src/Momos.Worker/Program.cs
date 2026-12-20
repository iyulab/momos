using Microsoft.Extensions.Hosting;
using Momos.Worker.SelfUpdate;

namespace Momos.Worker;

// Named explicitly (not a top-level-statement `Program`) because `Momos.Worker.Tests`
// references both this assembly and `Momos.Host`'s assembly, and Host's own top-level
// `Program` is deliberately public (WebApplicationFactory<Program> needs it) — an
// implicit `Program` here would collide (CS0433) in any file that references both.
internal static class WorkerProgram
{
    private static void Main(string[] args)
    {
        // Before the settings are read: they hold the keys.
        ProcessMemory.KeepFromDumps();

        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
        });

        // The content root above is the directory this binary sits in. On an installed Worker that
        // is a versioned directory, one level below where the operator's settings file lives, so the
        // default content-root-relative lookup alone would never find it.
        WorkerInstallLayout.AddInstalledSettings(builder.Configuration, AppContext.BaseDirectory);

        // Each call is a no-op unless the process is actually running under that platform's
        // service manager (SCM / systemd) — safe to register both unconditionally on every OS.
        builder.Services.AddWindowsService();
        builder.Services.AddSystemd();

        builder.Services.AddMomosWorker(builder.Configuration);

        var host = builder.Build();
        host.Run();
    }
}
