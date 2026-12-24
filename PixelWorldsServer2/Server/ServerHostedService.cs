using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using PixelWorldsServer.Server.Event;
using PixelWorldsServer.Server.Network;
using PixelWorldsServer.Server.Players;
using PixelWorldsServer.Server.Worlds;

namespace PixelWorldsServer.Server;

public class ServerHostedService : IHostedService
{
    private readonly TcpServer m_TcpServer;
    private readonly WorldManager m_WorldManager;
    private readonly EventManager m_EventManager;
    private readonly PlayerManager m_PlayerManager;

    private readonly ILogger m_Logger;
    private readonly IHostApplicationLifetime m_Lifetime;

    private CancellationTokenSource? m_RunCts;
    private Task? m_NetworkTask;
    private Task? m_MonitorTask;

    public ServerHostedService(TcpServer tcpServer, WorldManager worldManager, EventManager eventManager, PlayerManager playerManager, ILogger<ServerHostedService> logger, IHostApplicationLifetime lifetime)
    {
        m_Logger = logger;
        m_TcpServer = tcpServer;
        m_WorldManager = worldManager;
        m_EventManager = eventManager;
        m_PlayerManager = playerManager;
        m_Lifetime = lifetime;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        m_Logger.LogInformation("Loading important worlds..");

        for (int i = 1; i <= 12; ++i)
        {
            // I could just copy existing world instead of loading it every fucking time but idc
            await m_WorldManager
                .LoadWorldFromBinaryAsync($"TUTORIAL{i}", "Data/tutorial-world.bin")
                .ConfigureAwait(false);
        }

        m_Logger.LogInformation("Loaded {0} worlds", m_WorldManager.GetWorldsCount());

        m_RunCts = new CancellationTokenSource();

        // Bind synchronously: if the port is unavailable this method throws and the
        // host fails startup instead of running without a listener.
        try
        {
            m_TcpServer.Bind();
        }
        catch
        {
            m_RunCts.Dispose();
            m_RunCts = null;
            throw;
        }

        var runToken = m_RunCts.Token;
        m_NetworkTask = m_TcpServer.StartAsync(runToken);
        m_MonitorTask = MonitorNetworkTaskAsync(m_NetworkTask, runToken);
    }

    private async Task MonitorNetworkTaskAsync(Task networkTask, CancellationToken runToken)
    {
        try
        {
            await networkTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            if (!runToken.IsCancellationRequested)
            {
                m_Logger.LogCritical(ex, "TCP server failed unexpectedly: {Message}", ex.Message);
            }
            else
            {
                return;
            }
        }

        if (!runToken.IsCancellationRequested && !m_Lifetime.ApplicationStopping.IsCancellationRequested)
        {
            m_Logger.LogCritical("TCP server stopped unexpectedly. Shutting down the server.");
            m_Lifetime.StopApplication();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        m_Logger.LogInformation("Stopping server...");

        var runCts = m_RunCts;
        try
        {
            runCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        m_TcpServer.Stop();

        if (m_NetworkTask is not null)
        {
            try
            {
                await m_NetworkTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                m_Logger.LogError(ex, "TCP server stopped with an error.");
            }
        }

        if (m_MonitorTask is not null)
        {
            try
            {
                await m_MonitorTask.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                m_Logger.LogError(ex, "Error while supervising the TCP server.");
            }
        }

        // Connections have finished and cleaned up their players. Drain any
        // remaining event workers before taking the final save.
        try
        {
            await m_EventManager.CompleteAllAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            m_Logger.LogError(ex, "Failed to finish pending event handlers.");
        }

        m_Logger.LogInformation("Saving all players and worlds...");

        try
        {
            await Task.WhenAll(
                m_WorldManager.SaveAllWorldsAsync(),
                m_PlayerManager.SaveAllPlayersAsync()).ConfigureAwait(false);

            m_Logger.LogInformation("All players and worlds are saved!");
        }
        finally
        {
            runCts?.Dispose();
            if (ReferenceEquals(m_RunCts, runCts))
            {
                m_RunCts = null;
            }
        }
    }
}
