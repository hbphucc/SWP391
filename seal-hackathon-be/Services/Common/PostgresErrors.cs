using Npgsql;

namespace SEAL.NET.Services.Common
{
    public static class PostgresErrors
    {
        /// <summary>
        /// True when PostgreSQL rolled a transaction back because it clashed with a
        /// concurrent one: 40001 serialization_failure or 40P01 deadlock_detected.
        /// </summary>
        public static bool IsSerializationFailure(Exception ex)
        {
            for (Exception? inner = ex; inner != null; inner = inner.InnerException)
            {
                if (inner is PostgresException { SqlState: "40001" or "40P01" })
                    return true;
            }
            return false;
        }
    }
}
