using System.Net.Http.Headers;
using AgentSwarm.Master;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace AgentSwarm.IntegrationTests;

internal static class ApiClient
{
    /// <summary>A client of a started master that sends its key.</summary>
    public static HttpClient GetApiClient(this WebApplication master)
    {
        var http = master.GetTestClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", master.Services.GetRequiredService<ApiKey>().Value);
        return http;
    }
}
