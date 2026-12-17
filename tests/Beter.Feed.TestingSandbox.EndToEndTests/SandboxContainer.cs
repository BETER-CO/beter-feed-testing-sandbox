using System.Diagnostics;

namespace Beter.Feed.TestingSandbox.EndToEndTests;

/// <summary>
/// One container of the image under test, started the way the quickstart starts it:
/// <c>docker run -p &lt;port&gt;:51858 -v &lt;directory&gt;:/output &lt;image&gt;</c>. The image is
/// named by the <c>SANDBOX_IMAGE</c> environment variable. The directory mounted at
/// <c>/output</c> is a temporary one, removed with the container.
/// </summary>
public class SandboxContainer : IAsyncLifetime
{
    public const string ImageVariable = "SANDBOX_IMAGE";
    public const string VersionVariable = "SANDBOX_VERSION";

    private const int ContainerPort = 51858;
    private const string ContainerOutput = "/output";
    private static readonly TimeSpan StartPatience = TimeSpan.FromSeconds(90);

    private string? _containerId;

    /// <summary>Gets the version the image was built with, when the build states it.</summary>
    public static string? ExpectedVersion => Environment.GetEnvironmentVariable(VersionVariable) is { Length: > 0 } version
        ? version
        : null;

    /// <summary>Gets the directory of the host mounted at <c>/output</c>: a run writes to <c>runs/&lt;runId&gt;/</c> under it.</summary>
    public string OutputDirectory { get; } = Path.Combine(Path.GetTempPath(), "sandbox-output-" + Guid.NewGuid().ToString("N"));

    public Uri BaseAddress { get; private set; } = null!;

    public HttpClient Client { get; private set; } = null!;

    /// <summary>Gets a value indicating whether a directory of the host is mounted at <c>/output</c>.</summary>
    protected virtual bool MountsOutput => true;

    public async Task InitializeAsync()
    {
        var image = Environment.GetEnvironmentVariable(ImageVariable);
        if (string.IsNullOrWhiteSpace(image))
        {
            throw new InvalidOperationException(
                $"Set {ImageVariable} to the image to test, for example {ImageVariable}=beter-feed-testing-sandbox:local.");
        }

        List<string> run = ["run", "--detach", "--publish", $"127.0.0.1::{ContainerPort}"];
        if (MountsOutput)
        {
            Directory.CreateDirectory(OutputDirectory);
            run.AddRange(["--volume", $"{OutputDirectory}:{ContainerOutput}"]);
            if (!OperatingSystem.IsWindows())
            {
                // A directory of the host keeps its owner inside the container: the sandbox writes to it as that owner.
                run.AddRange(["--user", $"{(await Run("id", "-u")).Trim()}:{(await Run("id", "-g")).Trim()}"]);
            }
        }

        run.Add(image);
        _containerId = (await Docker([.. run])).Trim();
        var binding = (await Docker("port", _containerId, $"{ContainerPort}/tcp"))
            .Split(Environment.NewLine.ToCharArray(), StringSplitOptions.RemoveEmptyEntries)[0]
            .Trim();
        BaseAddress = new Uri($"http://127.0.0.1:{binding[(binding.LastIndexOf(':') + 1)..]}");
        Client = new HttpClient { BaseAddress = BaseAddress, Timeout = TimeSpan.FromSeconds(10) };

        await WaitUntilHealthy();
    }

    public async Task DisposeAsync()
    {
        Client?.Dispose();
        if (_containerId is not null)
        {
            await Docker("rm", "--force", _containerId);
        }

        if (Directory.Exists(OutputDirectory))
        {
            Directory.Delete(OutputDirectory, recursive: true);
        }
    }

    private static Task<string> Docker(params string[] arguments) => Run("docker", arguments);

    private static async Task<string> Run(string program, params string[] arguments)
    {
        var start = new ProcessStartInfo(program)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"{program} did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await process.WaitForExitAsync(timeout.Token);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"{program} {string.Join(' ', arguments)} exited {process.ExitCode}: {await error}");
        }

        return await output;
    }

    private async Task WaitUntilHealthy()
    {
        var watch = Stopwatch.StartNew();
        Exception? last = null;
        while (watch.Elapsed < StartPatience)
        {
            try
            {
                using var response = await Client.GetAsync("/api/health");
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException)
            {
                last = exception;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500));
        }

        var logs = _containerId is null ? string.Empty : await Docker("logs", "--tail", "50", _containerId);
        throw new TimeoutException(
            $"The container did not answer /api/health within {StartPatience.TotalSeconds} s. {last?.Message}{Environment.NewLine}{logs}");
    }
}
