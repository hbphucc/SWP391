using Npgsql;

namespace SEAL.NET.Services.Common
{
    public static class PostgresErrors
    {
        /// <summary>
        /// True when PostgreSQL rolled a transaction back because it clashed with a
        /// concurrent one: 40001 serialization_failure or 40P01 deadlock_detected.
        /// </summary>
        public static bool IsSerializationFailure(Exception ex) => HasSqlState(ex, "40001", "40P01");

        /// <summary>True when a unique index refused the row (23505).</summary>
        public static bool IsUniqueViolation(Exception ex) => HasSqlState(ex, "23505");

        private static bool HasSqlState(Exception ex, params string[] states)
        {
            for (Exception? inner = ex; inner != null; inner = inner.InnerException)
            {
                if (inner is PostgresException postgres && states.Contains(postgres.SqlState))
                    return true;
            }
            return false;
        }
    }
}
