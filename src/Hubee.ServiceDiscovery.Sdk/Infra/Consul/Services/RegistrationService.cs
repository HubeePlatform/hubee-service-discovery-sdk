using System;
using Consul;
using System.IO;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Hubee.ServiceDiscovery.Sdk.Core.Models;
using Hubee.ServiceDiscovery.Sdk.Core.Helpers;
using IHostingEnvironment = Microsoft.AspNetCore.Hosting.IHostingEnvironment;

namespace Hubee.ServiceDiscovery.Sdk.Infra.Consul.Services
{
    internal class RegistrationService : IHostedService
    {
        // The deregister must not hold the shutdown when Consul does not answer.
        private static readonly TimeSpan ConsulTimeout = TimeSpan.FromSeconds(3);

        private readonly CancellationTokenSource _stoppingCancellationTokenSource = new CancellationTokenSource();
        private readonly IConsulClient _consulClient;
        private readonly IHostingEnvironment _hostingEnvironment;
        private readonly IServer _server;
        private readonly IOptions<HubeeServiceDiscoveryConfig> _config;
        private string _instanceRegistrationId;
        private int _deregistered;
        private readonly ILogger<RegistrationService> _logger;
        private readonly IApplicationLifetime _applicationLifetime;

        public RegistrationService(
            IConsulClient consulClient,
            IHostingEnvironment hostingEnvironment,
            IServer server,
            IOptions<HubeeServiceDiscoveryConfig> config,
            ILogger<RegistrationService> logger,
            IApplicationLifetime applicationLifetime
            )
        {
            _consulClient = consulClient;
            _hostingEnvironment = hostingEnvironment;
            _server = server;
            _config = config;
            _logger = logger;
            _applicationLifetime = applicationLifetime;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            // async void on purpose: a registration failure must reach the process and stop it, instead of staying in an
            // unobserved task and leaving an instance that serves but is not in Consul.
            _applicationLifetime.ApplicationStarted.Register(async () => await RegisterAsync());

            // ApplicationStopping fires while Kestrel still accepts connections; StopAsync only runs after Kestrel has stopped
            // and finished the requests in flight. Leaving Consul here shortens the time Kong keeps sending to a closed port,
            // and Kong retries a refused connection on another replica.
            _applicationLifetime.ApplicationStopping.Register(() => DeregisterAsync("ApplicationStopping").GetAwaiter().GetResult());

            return Task.CompletedTask;
        }

        // Fallback when the deregister on ApplicationStopping failed. It ignores the host token, which arrives cancelled
        // when the requests in flight used the whole shutdown timeout.
        public Task StopAsync(CancellationToken cancellationToken) => DeregisterAsync("StopAsync");

        private async Task RegisterAsync()
        {
            var servicePort = ServiceHelper.GetPort(_server);
            var serviceIp = ServiceHelper.GetNonLoopbackIp();

            _instanceRegistrationId = _config.Value.GetInstanceRegistrationId();

            var registration = new AgentServiceRegistration
            {
                ID = _instanceRegistrationId,
                Name = _config.Value.ServiceName,
                Address = serviceIp,
                Port = servicePort,
                Check = new AgentServiceCheck
                {
                    HTTP = $"http://{serviceIp}:{servicePort}/{_config.Value.HealthCheck.Endpoint}",
                    Interval = TimeSpan.FromSeconds(_config.Value.HealthCheck.Interval),
                    DeregisterCriticalServiceAfter = TimeSpan.FromSeconds(_config.Value.HealthCheck.DeregisterCriticalServiceAfter),
                }
            };

            await _consulClient.Agent.ServiceRegister(registration, _stoppingCancellationTokenSource.Token);

            RegisterConsulInstanceId();
        }

        private async Task DeregisterAsync(string origin)
        {
            var instanceId = _instanceRegistrationId;
            if (instanceId == null || Interlocked.Exchange(ref _deregistered, 1) == 1)
                return;

            _stoppingCancellationTokenSource.Cancel();
            try
            {
                using (var timeout = new CancellationTokenSource(ConsulTimeout))
                {
                    await _consulClient.Agent.ServiceDeregister(instanceId, timeout.Token);
                }
                _logger.LogInformation($"Service discovery: {instanceId} deregistered ({origin})");
            }
            catch (ConsulRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // The deploy (up_service.sh) already took the instance out of Consul.
                _logger.LogInformation($"Service discovery: {instanceId} was already out of Consul ({origin})");
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref _deregistered, 0);
                _logger.LogError(ex, $"Service discovery: deregister of {instanceId} failed ({origin})");
            }
        }

        private void RegisterConsulInstanceId()
        {
            File.WriteAllText(Path.Combine(_hostingEnvironment.ContentRootPath, @"App.properties"),
                $"consul.instance-id={_instanceRegistrationId}");
        }
    }
}
