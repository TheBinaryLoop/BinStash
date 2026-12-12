// Copyright (C) 2025-2026  Lukas Eßmann
// 
//      This program is free software: you can redistribute it and/or modify
//      it under the terms of the GNU Affero General Public License as published
//      by the Free Software Foundation, either version 3 of the License, or
//      (at your option) any later version.
// 
//      This program is distributed in the hope that it will be useful,
//      but WITHOUT ANY WARRANTY; without even the implied warranty of
//      MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//      GNU Affero General Public License for more details.
// 
//      You should have received a copy of the GNU Affero General Public License
//      along with this program.  If not, see <https://www.gnu.org/licenses/>.

namespace BinStash.Server.Email.Providers;

public sealed class BrevoEmailProvider : IEmailProvider
{
    private readonly ILogger<BrevoEmailProvider> _logger;
    private readonly HttpClient _httpClient;
    
    private bool _isSetup = false;
    
    public BrevoEmailProvider(ILogger<BrevoEmailProvider> logger, HttpClient httpClient)
    {
        _logger = logger;
        _httpClient = httpClient;
    }
    
    public void Setup(string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ArgumentException("API key cannot be null or whitespace.", nameof(apiKey));
        }
        
        _httpClient.DefaultRequestHeaders.Clear();
        _httpClient.DefaultRequestHeaders.Add("api-key", apiKey);
        
        _httpClient.BaseAddress = new Uri("https://api.brevo.com/v3/");
        
        _isSetup = true;
    }
    
    public async Task SendEmailAsync(string senderName, string senderEmail, string recipientEmail, string subject, string htmlContent, string replyToEmail, CancellationToken cancellationToken = default)
    {
        if (!_isSetup)
        {
            throw new InvalidOperationException("BrevoEmailProvider is not set up. Call Setup() with a valid API key before sending emails.");
        }
        
        var payload = new
        {
            htmlContent,
            sender = new
            {
                name = senderName,
                email = senderEmail
            },
            subject,
            to = new[]
            {
                new
                {
                    email = recipientEmail
                }
            }
        };

        var response = await _httpClient.PostAsJsonAsync("smtp/email", payload, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var errorContent = await response.Content.ReadAsStringAsync();
            _logger.LogError("Failed to send email via Brevo. Status Code: {StatusCode}, Response: {Response}",
                response.StatusCode, errorContent);
            throw new InvalidOperationException("Failed to send email via Brevo.");
        }
        var responseContent = await response.Content.ReadFromJsonAsync<object>();
        _logger.LogInformation("Email sent to {ToEmail} via Brevo. Result: {@MessageId}", recipientEmail, responseContent);
    }
}