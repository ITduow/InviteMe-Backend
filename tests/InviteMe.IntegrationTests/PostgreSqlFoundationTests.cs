namespace InviteMe.IntegrationTests;

public sealed class PostgreSqlFactAttribute : FactAttribute
{
    public PostgreSqlFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("INVITEME_TEST_POSTGRES") != "1" &&
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("INVITEME_TEST_CONNECTION_STRING")))
            Skip = "Set INVITEME_TEST_CONNECTION_STRING or INVITEME_TEST_POSTGRES=1 with Docker running.";
    }
}
