using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Consul;
using Hubee.ServiceDiscovery.Sdk.Core.Models;
using Hubee.ServiceDiscovery.Sdk.Infra.Consul.Services;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;
using IHostingEnvironment = Microsoft.AspNetCore.Hosting.IHostingEnvironment;

namespace Hubee.ServiceDiscovery.Sdk.Tests.Infra
{
    public class RegistrationServiceTest : IDisposable
    {
        private readonly Mock<IAgentEndpoint> _agent = new Mock<IAgentEndpoint>();
        private readonly FakeApplicationLifetime _lifetime = new FakeApplicationLifetime();
        private readonly string _contentRoot = Path.Combine(Path.GetTempPath(), $"sd-sdk-test-{Guid.NewGuid():N}");
        private readonly RegistrationService _service;
        private AgentServiceRegistration _registered;

        public RegistrationServiceTest()
        {
            Directory.CreateDirectory(_contentRoot);

            _agent.Setup(agent => agent.ServiceRegister(It.IsAny<AgentServiceRegistration>(), It.IsAny<CancellationToken>()))
                .Callback<AgentServiceRegistration, CancellationToken>((registration, _) => _registered = registration)
                .ReturnsAsync(new WriteResult());
            var consul = new Mock<IConsulClient>();
            consul.Setup(client => client.Agent).Returns(_agent.Object);

            var addresses = new ServerAddressesFeature();
            addresses.Addresses.Add("http://+:80");
            var features = new FeatureCollection();
            features.Set<IServerAddressesFeature>(addresses);
            var server = new Mock<IServer>();
            server.Setup(s => s.Features).Returns(features);

            var environment = new Mock<IHostingEnvironment>();
            environment.Setup(e => e.ContentRootPath).Returns(_contentRoot);

            var config = Options.Create(new HubeeServiceDiscoveryConfig
            {
                ServiceName = "TestApp",
                HealthCheck = new HealthCheckConfig { Endpoint = "healthcheck", Interval = 10, DeregisterCriticalServiceAfter = 300 }
            });

            _service = new RegistrationService(consul.Object, environment.Object, server.Object, config,
                NullLogger<RegistrationService>.Instance, _lifetime);
        }

        public void Dispose() => Directory.Delete(_contentRoot, recursive: true);

        [Fact]
        public async Task Should_RegisterWithServerPortAndHealthCheck_When_ApplicationStarted()
        {
            await StartAsync();

            Assert.Equal("TestApp", _registered.Name);
            Assert.StartsWith("TestApp-", _registered.ID);
            Assert.Equal(80, _registered.Port);
            Assert.Equal($"http://{_registered.Address}:80/healthcheck", _registered.Check.HTTP);
            Assert.Equal(TimeSpan.FromSeconds(10), _registered.Check.Interval);
        }

        [Fact]
        public async Task Should_DeregisterTheRegisteredInstance_When_ApplicationStopping()
        {
            await StartAsync();

            _lifetime.StopApplication();

            _agent.Verify(agent => agent.ServiceDeregister(_registered.ID, It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task Should_NotDeregisterAgain_When_StopAsyncRunsAfterApplicationStopping()
        {
            await StartAsync();

            _lifetime.StopApplication();
            await _service.StopAsync(CancellationToken.None);

            _agent.Verify(agent => agent.ServiceDeregister(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task Should_DeregisterInStopAsync_When_DeregisterOnApplicationStoppingFailed()
        {
            await StartAsync();
            _agent.SetupSequence(agent => agent.ServiceDeregister(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("consul unreachable"))
                .ReturnsAsync(new WriteResult());

            _lifetime.StopApplication();
            await _service.StopAsync(CancellationToken.None);

            _agent.Verify(agent => agent.ServiceDeregister(_registered.ID, It.IsAny<CancellationToken>()), Times.Exactly(2));
        }

        [Fact]
        public async Task Should_DeregisterWithItsOwnTimeout_When_HostTokenIsAlreadyCancelled()
        {
            await StartAsync();
            CancellationToken? tokenAtCall = null;
            bool? cancelledAtCall = null;
            _agent.Setup(agent => agent.ServiceDeregister(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback<string, CancellationToken>((_, token) => { tokenAtCall = token; cancelledAtCall = token.IsCancellationRequested; })
                .ReturnsAsync(new WriteResult());

            await _service.StopAsync(new CancellationToken(canceled: true));

            Assert.False(cancelledAtCall);
            Assert.True(tokenAtCall.Value.CanBeCanceled, "the deregister must have a time limit, so a hung Consul does not hold the shutdown");
        }

        [Fact]
        public async Task Should_FailTheProcess_When_ConsulIsUnreachableAtStartup()
        {
            _agent.Setup(agent => agent.ServiceRegister(It.IsAny<AgentServiceRegistration>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("consul unreachable"));
            await _service.StartAsync(CancellationToken.None);
            var context = new CapturingSynchronizationContext();
            var previous = SynchronizationContext.Current;

            SynchronizationContext.SetSynchronizationContext(context);
            try { _lifetime.NotifyStarted(); }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }

            // An async void method hands its exception to the captured context, which in a service is the thread pool and
            // ends the process; an unobserved task would post nothing.
            var (callback, state) = Assert.Single(context.Posted);
            Assert.Throws<HttpRequestException>(() => callback(state));
        }

        [Fact]
        public async Task Should_NotRetry_When_ConsulSaysTheInstanceIsAlreadyOut()
        {
            await StartAsync();
            _agent.Setup(agent => agent.ServiceDeregister(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new ConsulRequestException("Unknown service ID", HttpStatusCode.NotFound));

            _lifetime.StopApplication();
            await _service.StopAsync(CancellationToken.None);

            _agent.Verify(agent => agent.ServiceDeregister(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public async Task Should_NotCallConsul_When_ApplicationStopsBeforeItStarted()
        {
            await _service.StartAsync(CancellationToken.None);

            _lifetime.StopApplication();
            await _service.StopAsync(CancellationToken.None);

            _agent.Verify(agent => agent.ServiceDeregister(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        private async Task StartAsync()
        {
            await _service.StartAsync(CancellationToken.None);
            _lifetime.NotifyStarted();
        }

        private sealed class CapturingSynchronizationContext : SynchronizationContext
        {
            public List<(SendOrPostCallback Callback, object State)> Posted { get; } = new List<(SendOrPostCallback, object)>();

            public override void Post(SendOrPostCallback d, object state) => Posted.Add((d, state));
        }

#pragma warning disable CS0618 // the SDK depends on IApplicationLifetime, kept for every .NET version the services run
        private sealed class FakeApplicationLifetime : IApplicationLifetime
        {
            private readonly CancellationTokenSource _started = new CancellationTokenSource();
            private readonly CancellationTokenSource _stopping = new CancellationTokenSource();
            private readonly CancellationTokenSource _stopped = new CancellationTokenSource();

            public CancellationToken ApplicationStarted => _started.Token;
            public CancellationToken ApplicationStopping => _stopping.Token;
            public CancellationToken ApplicationStopped => _stopped.Token;

            public void NotifyStarted() => _started.Cancel();
            public void StopApplication() => _stopping.Cancel();
        }
#pragma warning restore CS0618
    }
}
