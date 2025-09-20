using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

public class WeatherModel : PageModel
{
    private readonly IWeatherClient _client;

    public WeatherModel(IWeatherClient client) => _client = client;

    [BindProperty(SupportsGet = true)]
    public string City { get; set; } = "Pretoria";

    [BindProperty(SupportsGet = true)]
    public string? Country { get; set; } = "ZA";

    public WeatherApiResponse? Data { get; set; }
    public string? Error { get; set; }

    public async Task OnGet()
    {
        try
        {
            Data = await _client.GetWeatherAsync(City, Country);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }
}
