using System;
using Microsoft.Xrm.Sdk;
using Moq;
using Xunit;
using DCFS.ColaCalculator;

namespace DCFS.ColaCalculator.Tests
{
    public class ColaCalculatorPluginTests
    {
        [Fact]
        public void Execute_ShouldCreateProjections_WhenChildIsUnder18()
        {
            var target = new Entity("incident", Guid.NewGuid());
            target["dcfs_childbirthdate"] = DateTime.Now.AddYears(-5);
            target["dcfs_benefittype"] = new OptionSetValue(1);

            var serviceMock = new Mock<IOrganizationService>();
            var contextMock = new Mock<IPluginExecutionContext>();
            contextMock.Setup(c => c.InputParameters).Returns(new ParameterCollection { { "Target", target } });

            var factoryMock = new Mock<IOrganizationServiceFactory>();
            factoryMock.Setup(f => f.CreateOrganizationService(It.IsAny<Guid?>())).Returns(serviceMock.Object);

            var tracingMock = new Mock<ITracingService>();

            var serviceProviderMock = new Mock<IServiceProvider>();
            serviceProviderMock.Setup(s => s.GetService(typeof(IPluginExecutionContext))).Returns(contextMock.Object);
            serviceProviderMock.Setup(s => s.GetService(typeof(IOrganizationServiceFactory))).Returns(factoryMock.Object);
            serviceProviderMock.Setup(s => s.GetService(typeof(ITracingService))).Returns(tracingMock.Object);

            var plugin = new ColaCalculatorPlugin();
            plugin.Execute(serviceProviderMock.Object);

            serviceMock.Verify(s => s.Create(It.IsAny<Entity>()), Times.Exactly(13)); // Ages 5 to 17 = 13 years
        }
    }
}
