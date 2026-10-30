using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace BloodNetwork.IntegrationTests;

public class CustomWebApplicationFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        // Tests register and log in many users from one client IP; the production limits (10
        // auth requests / minute etc.) would turn those into 429s. Rate limiting itself is covered
        // separately in RateLimitEnforcementTests, which sets small limits explicitly.
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["RateLimit:AuthPerMinute"] = "100000",
            ["RateLimit:ApiPerMinute"] = "100000",
            ["RateLimit:SearchPerMinute"] = "100000",
            ["RateLimit:ChatBurst"] = "100000",
            ["RateLimit:ChatPerMinute"] = "100000",
        }));
    }
}
