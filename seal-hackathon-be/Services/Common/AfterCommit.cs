using SEAL.NET.Data;

namespace SEAL.NET.Services.Common
{
    public static class AfterCommit
    {
        /// <summary>
        /// Sends notices once the data is saved. The change already stands, so a notice
        /// that fails is logged and must not make the request look like it failed.
        /// </summary>
        public static async Task NotifyAsync(ApplicationDbContext db, ILogger logger, Func<Task> send)
        {
            try
            {
                await send();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "The change was saved, but a notice about it could not be sent.");
                // The unsent notice is still tracked and would be saved, or fail, with the next change.
                db.ChangeTracker.Clear();
            }
        }
    }
}
