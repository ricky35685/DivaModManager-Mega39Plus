using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DivaModManager.Batch
{
    // The work list is frozen before the first await. Changing a filter or
    // rescanning a catalog cannot cause additional folders to enter the run.
    internal static class BatchQueue
    {
        private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

        internal static string[] Snapshot(IEnumerable<string> folders) =>
            folders.Where(BatchGuard.IsFolderName).Distinct(Names).ToArray();

        internal static async Task<Dictionary<string, BatchResult>> RunAsync(IEnumerable<string> folders,
            Func<string, CancellationToken, Task<BatchResult>> run,
            Action<string, BatchResult> report, CancellationToken token)
        {
            var results = new Dictionary<string, BatchResult>(Names);
            foreach (var folder in Snapshot(folders))
            {
                BatchResult result;
                try
                {
                    token.ThrowIfCancellationRequested();
                    report?.Invoke(folder, new BatchResult(BatchState.Running, "正在核对目录…"));
                    result = await run(folder, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    result = new BatchResult(BatchState.Cancelled, "已取消，未继续处理。");
                }
                catch (OperationCanceledException)
                {
                    result = BatchResult.Fail("下载或查询超时，可单独重试这一项。");
                }
                catch (InvalidDataException ex)
                {
                    result = BatchResult.FromValidation(ex);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    result = BatchResult.Fail(UserErrorMessage.From(ex));
                }
                results.Add(folder, result);
                report?.Invoke(folder, result);
            }
            return results;
        }
    }
}
