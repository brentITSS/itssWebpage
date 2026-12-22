using email_processor_function.Services.PdfForm;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

namespace email_processor_function.Functions;

public class ProcessPdfFormEmailsFunction
{
    private readonly PdfFormEmailProcessor _processor;
    private readonly ILogger<ProcessPdfFormEmailsFunction> _logger;

    public ProcessPdfFormEmailsFunction(
        PdfFormEmailProcessor processor,
        ILogger<ProcessPdfFormEmailsFunction> logger)
    {
        _processor = processor;
        _logger = logger;
    }

    [Function("ProcessPdfFormEmails")]
    public async Task Run([TimerTrigger("0 */5 * * * *")] TimerInfo timer, CancellationToken cancellationToken)
    {
        _logger.LogInformation("PDF form email processing started at {TimestampUtc}.", DateTime.UtcNow);
        try
        {
            await _processor.ProcessAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PDF form email processing failed.");
            throw;
        }
    }
}
