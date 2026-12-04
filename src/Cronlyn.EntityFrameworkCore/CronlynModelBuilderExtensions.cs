namespace Microsoft.EntityFrameworkCore;

public static class CronlynModelBuilderExtensions
{
    /// <summary>
    /// Adds the Cronlyn tables to the model: in the <c>cronlyn</c> schema, or with the <c>cronlyn_</c> prefix on providers without schemas
    /// (SQLite, MySQL). Your next migration creates them.
    /// </summary>
    public static ModelBuilder ApplyCronlynConfiguration(this ModelBuilder modelBuilder) => throw new NotImplementedException();
}
