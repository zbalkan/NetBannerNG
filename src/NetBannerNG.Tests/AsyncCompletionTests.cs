using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NetBannerNG.Tests
{
    [TestClass]
    public class AsyncCompletionTests
    {
        [TestMethod]
        public async Task AwaitCompletionAsync_CompletesWhenOperationCompletes()
        {
            await NamedPipeClient.AwaitCompletionAsync(Task.CompletedTask, CancellationToken.None).ConfigureAwait(false);
        }

        [TestMethod]
        public async Task AwaitCompletionAsync_ObservesCancellation()
        {
            using var cancellation = new CancellationTokenSource();
            var operation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = NamedPipeClient.AwaitCompletionAsync(operation.Task, cancellation.Token);
            cancellation.Cancel();
            try
            {
                await pending.ConfigureAwait(false);
                Assert.Fail("Expected cancellation.");
            }
            catch (OperationCanceledException)
            {
                Assert.IsTrue(pending.IsCanceled);
                Assert.IsFalse(operation.Task.IsCompleted);
            }
        }
    }
}
