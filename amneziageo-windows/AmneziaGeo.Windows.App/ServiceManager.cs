using System.Diagnostics;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Installs and controls the AmneziaGeo Windows services (per-tunnel and the agent).
/// </summary>
internal sealed class ServiceManager
{
    // Polls while a service settles after a stop or a start.
    private const int SettleWaitMs = 500;
    private const int StopAttempts = 6;
    private const int StartAttempts = 20;

    /// <summary>
    /// Creates the tunnel service for an already-stored config, rebinding an existing one to the owner's data root.
    /// </summary>
    public int CreateService(string name, string? ownerRoot = null)
    {
        var serviceName = TunnelPaths.ServiceName(name);
        // Quote the name and owner root: they become part of the service ImagePath re-parsed into argv.
        var root = string.IsNullOrEmpty(ownerRoot) ? string.Empty : $" --root \"{ownerRoot}\"";
        var binPath = $"\"{ServiceHost()}\" --service \"{name}\"{root}";
        if (Exists(name))
        {
            RestartOnCrash(serviceName);
            // The tunnel reads its library from the root baked into ImagePath, and the owner may have changed
            // since the service was created.
            return string.IsNullOrEmpty(ownerRoot) ? 0 : Run("config", serviceName, "binPath=", binPath).Code;
        }

        var created = Sc(
            "create",
            serviceName,
            "binPath=",
            binPath,
            "type=",
            "own",
            "start=",
            "demand",
            "obj=",
            "LocalSystem",
            "DisplayName=",
            $"AmneziaGeo Tunnel {name}");
        if (created != 0)
        {
            return created;
        }

        RestartOnCrash(serviceName);
        return Sc("sidtype", serviceName, "unrestricted");
    }

    /// <summary>
    /// Returns whether the tunnel service exists.
    /// </summary>
    public bool Exists(string name)
    {
        return QueryState(name) != "ABSENT";
    }

    /// <summary>
    /// Returns the service state as RUNNING, STOPPED, PENDING, or ABSENT.
    /// </summary>
    public string QueryState(string name)
    {
        return StateOf(TunnelPaths.ServiceName(name));
    }

    /// <summary>
    /// Returns the process id of the running tunnel service, or 0.
    /// </summary>
    public uint QueryPid(string name)
    {
        return ProcessCatalog.PidOf(TunnelPaths.ServiceName(name));
    }

    /// <summary>
    /// Returns the agent service state as RUNNING, STOPPED, PENDING, or ABSENT.
    /// </summary>
    public string AgentState()
    {
        return StateOf(TunnelPaths.AgentServiceName());
    }

    private static string StateOf(string serviceName)
    {
        var (code, output, _) = Run("query", serviceName);
        if (code == 1060)
        {
            return "ABSENT";
        }

        if (output.Contains("RUNNING", StringComparison.Ordinal))
        {
            return "RUNNING";
        }

        if (output.Contains("STOPPED", StringComparison.Ordinal))
        {
            return "STOPPED";
        }

        if (output.Contains("PENDING", StringComparison.Ordinal))
        {
            return "PENDING";
        }

        return "ABSENT";
    }

    /// <summary>
    /// Stops and removes a tunnel service.
    /// </summary>
    public int Uninstall(string name)
    {
        Sc("stop", TunnelPaths.ServiceName(name));
        return Sc("delete", TunnelPaths.ServiceName(name));
    }

    /// <summary>
    /// Removes a tunnel service without printing the service-control output.
    /// </summary>
    public int DeleteService(string name)
    {
        return Run("delete", TunnelPaths.ServiceName(name)).Code;
    }

    /// <summary>
    /// Starts a tunnel service.
    /// </summary>
    public int Start(string name)
    {
        return Sc("start", TunnelPaths.ServiceName(name));
    }

    /// <summary>
    /// Stops a tunnel service.
    /// </summary>
    public int Stop(string name)
    {
        return Sc("stop", TunnelPaths.ServiceName(name));
    }

    /// <summary>
    /// Starts a tunnel service without printing the service-control output.
    /// </summary>
    public int StartQuiet(string name)
    {
        return Run("start", TunnelPaths.ServiceName(name)).Code;
    }

    /// <summary>
    /// Starts a tunnel service until cancelled.
    /// </summary>
    public async Task<int> StartQuietAsync(string name, CancellationToken ct)
    {
        var start = new ProcessStartInfo("sc.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("start");
        start.ArgumentList.Add(TunnelPaths.ServiceName(name));
        using var process = Process.Start(ChildOutput.OfSystem(start))!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            return process.ExitCode;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
            }

            await process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(output, error).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Identifies a tunnel service awaiting startup.
    /// </summary>
    public bool IsStarting(string name)
    {
        return Run("query", TunnelPaths.ServiceName(name)).Output.Contains("START_PENDING", StringComparison.Ordinal);
    }

    /// <summary>
    /// Stops a tunnel service without printing the service-control output.
    /// </summary>
    public int StopQuiet(string name)
    {
        return Run("stop", TunnelPaths.ServiceName(name)).Code;
    }

    /// <summary>
    /// Takes the restart after a crash off a tunnel service whose process is about to be ended on purpose.
    /// </summary>
    public void KeepDown(string name)
    {
        Run("failure", TunnelPaths.ServiceName(name), "reset=", "0", "actions=", string.Empty);
    }

    /// <summary>
    /// Stops a service of the system under the name it carries itself and starts it again. Answers whether
    /// it stands afterwards; a service its own trigger brings straight back answers that it is running
    /// already, which is not a fault.
    /// </summary>
    public bool Recycle(string service)
    {
        Run("stop", service);
        Await(service, "STOPPED", StopAttempts);
        Run("start", service);
        return Await(service, "RUNNING", StartAttempts);
    }

    /// <summary>
    /// Prints the status of a tunnel service.
    /// </summary>
    public int Status(string name)
    {
        return Sc("query", TunnelPaths.ServiceName(name));
    }

    /// <summary>
    /// Installs the always-on agent service bound to a profile or single-config target.
    /// </summary>
    public int InstallAgent(string target)
    {
        var serviceName = TunnelPaths.AgentServiceName();
        // Quote the target: it is re-parsed from ImagePath into argv.
        var binPath = $"\"{ServiceHost()}\" --agent \"{target}\"";
        var created = Sc(
            "create",
            serviceName,
            "binPath=",
            binPath,
            "type=",
            "own",
            "start=",
            "auto",
            "obj=",
            "LocalSystem",
            "DisplayName=",
            "AmneziaGeo Agent");
        if (created != 0)
        {
            return created;
        }

        RestartOnCrash(serviceName);
        return 0;
    }

    /// <summary>
    /// Stops and removes the agent service.
    /// </summary>
    public int UninstallAgent()
    {
        Sc("stop", TunnelPaths.AgentServiceName());
        return Sc("delete", TunnelPaths.AgentServiceName());
    }

    /// <summary>
    /// Starts the agent service.
    /// </summary>
    public int StartAgent()
    {
        return Sc("start", TunnelPaths.AgentServiceName());
    }

    /// <summary>
    /// Stops the agent service.
    /// </summary>
    public int StopAgent()
    {
        return Sc("stop", TunnelPaths.AgentServiceName());
    }

    /// <summary>
    /// Stops the agent service without printing the service-control output.
    /// </summary>
    public int StopAgentQuiet()
    {
        return Run("stop", TunnelPaths.AgentServiceName()).Code;
    }

    /// <summary>
    /// Prints the status of the agent service.
    /// </summary>
    public int AgentStatus()
    {
        return Sc("query", TunnelPaths.AgentServiceName());
    }

    // Has the service manager start a service again when its process dies without being stopped.
    private static void RestartOnCrash(string serviceName)
    {
        Run("failure", serviceName, "reset=", "3600", "actions=", "restart/2000/restart/5000/restart/30000");
    }

    // Resolves the service host executable, using the co-located apphost when hosted under dotnet.
    internal static string ServiceHost()
    {
        var host = Environment.ProcessPath!;
        if (!string.Equals(Path.GetFileNameWithoutExtension(host), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return host;
        }

        return Path.Combine(AppContext.BaseDirectory, "AmneziaGeo.exe");
    }

    private static int Sc(params string[] arguments)
    {
        var (code, output, error) = Run(arguments);
        Console.Write(output);
        if (error.Length > 0)
        {
            Console.Error.Write(error);
        }

        return code;
    }

    // Waits for a service to reach a state, and answers whether it got there.
    private static bool Await(string service, string state, int attempts)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (Run("query", service).Output.Contains(state, StringComparison.Ordinal))
            {
                return true;
            }

            Thread.Sleep(SettleWaitMs);
        }

        return false;
    }

    private static (int Code, string Output, string Error) Run(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("sc.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using (var process = Process.Start(ChildOutput.OfSystem(startInfo))!)
        {
            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            return (process.ExitCode, output, error);
        }
    }
}
