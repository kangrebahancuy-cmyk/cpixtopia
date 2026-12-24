using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace PixelWorldsServer.Server.Admin
{
    public class AdminConsoleService : IHostedService
    {
        private readonly AdminConsole m_Console;
        private readonly IHostApplicationLifetime m_Lifetime;
        private readonly ILogger<AdminConsoleService> m_Logger;

        private CancellationTokenSource? m_ConsoleCts;
        private CancellationTokenRegistration m_StoppingRegistration;
        private Task? m_ConsoleTask;

        public AdminConsoleService(AdminConsole console, IHostApplicationLifetime lifetime, ILogger<AdminConsoleService> logger)
        {
            m_Console = console;
            m_Lifetime = lifetime;
            m_Logger = logger;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            m_ConsoleCts = new CancellationTokenSource();
            var cts = m_ConsoleCts;

            m_StoppingRegistration = m_Lifetime.ApplicationStopping.Register(static state =>
            {
                try
                {
                    ((CancellationTokenSource)state!).Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }, cts);

            var consoleToken = cts.Token;
            m_ConsoleTask = Task.Run(() => RunConsoleAsync(consoleToken), CancellationToken.None);
            return Task.CompletedTask;
        }

        private async Task RunConsoleAsync(CancellationToken cancellationToken)
        {
            try
            {
                await m_Console.RunAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                // Observe and report failures instead of leaving an unobserved task.
                m_Logger.LogError(ex, "Admin console stopped due to an unhandled error.");
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            var cts = m_ConsoleCts;
            try
            {
                cts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            if (m_ConsoleTask is not null)
            {
                try
                {
                    await m_ConsoleTask.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    m_Logger.LogWarning("Admin console did not stop before the shutdown timeout.");
                }
                catch (Exception ex)
                {
                    m_Logger.LogError(ex, "Error while stopping the admin console.");
                }
            }

            m_StoppingRegistration.Dispose();
            cts?.Dispose();
            m_ConsoleCts = null;
            m_ConsoleTask = null;
        }
    }
}
