using System.Collections.Generic;
using System.Diagnostics.Tracing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NetBannerNG.Common;

namespace NetBannerNG.Tests
{
    [TestClass]
    public class RenderingTelemetryTests
    {
        [TestMethod]
        public void MeasureAndMark_EmitNamedEventsAndDisposeOnce()
        {
            using var listener = new EventListener();
            var events = new List<EventWrittenEventArgs>();
            listener.EventWritten += (_, args) =>
            {
                if (args.EventId == 1 && args.Payload?[0] is string name && name.StartsWith("Test.Rendering.", System.StringComparison.Ordinal))
                {
                    events.Add(args);
                }
            };
            listener.EnableEvents(RenderingTelemetry.Log, EventLevel.Informational);

            var scope = RenderingTelemetry.Measure("Test.Rendering.Scope", "TestSurface");
            Assert.IsNotNull(scope);
            scope.Dispose();
            scope.Dispose();
            RenderingTelemetry.Mark("Test.Rendering.Mark", "TestSurface");

            Assert.AreEqual(2, events.Count);
            Assert.AreEqual("Test.Rendering.Scope", events[0].Payload![0] as string);
            Assert.AreEqual("TestSurface", events[0].Payload![1] as string);
            Assert.IsTrue(events[0].Payload![2] is long elapsed && elapsed >= 0);
            Assert.AreEqual("Test.Rendering.Mark", events[1].Payload![0] as string);
            Assert.AreEqual(0L, (long)events[1].Payload![2]!);
        }
    }
}
