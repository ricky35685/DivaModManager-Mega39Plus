namespace DivaModManager.Batch
{
    internal enum BatchState { Ready, Running, Succeeded, Skipped, NeedsReview, Failed, Cancelled, Reverted, Linked }

    // Changed is independent of status. A second step (for example, saving an
    // install receipt) can fail after a verified folder swap has already succeeded.
    internal sealed record BatchResult(BatchState State, string Message, string Backup = null, bool Changed = false)
    {
        internal string PriorBackup { get; init; }
        internal bool CanLink { get; init; }

        internal static BatchResult Done(string message, string backup = null) =>
            new(BatchState.Succeeded, message, backup, true);

        internal static BatchResult Skip(string message) => new(BatchState.Skipped, message);

        internal static BatchResult Review(string message) => new(BatchState.NeedsReview, message);

        internal static BatchResult FromValidation(System.Exception error) =>
            SongPacks.PackDownloadClient.CanRetry(error)
                ? Fail(UserErrorMessage.From(error))
                : Review(UserErrorMessage.From(error));

        internal static BatchResult Fail(string message, string backup = null, bool changed = false) =>
            new(BatchState.Failed, message, backup, changed);
    }
}
