using System.Globalization;
using System.Text;
using Azure;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Specialized;
using email_processor_function.Services.PdfForm;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Graph;
using Microsoft.Graph.Models;
using Microsoft.Graph.Users.Item.Messages.Item.CreateReply;
namespace email_processor_function.Services.PdfForm;

public sealed class PdfFormEmailProcessor
{
    public const string CompletedCategory = "PDF Form Completed";
    public const string FailedCategory = "PDF Form Failed";
    public const string ProcessingCategory = "PDF Form Processing";

    private const string DefaultMailbox = "brent@itsystemsolutions.co.uk";
    private const string CompletedSuffix = "-completed.pdf";
    private const string FailureMarker = "The PDF form could not be completed.";
    private const string LockContainer = "pdf-form-email-locks";
    private const string LockBlob = "processor.lock";
    private const string CutoffBlob = "process-from-utc.txt";

    private static readonly string[] DefaultSenders =
    {
        "lpearson@lcc-lowestoft.co.uk",
        "leezil@itsystemsolutions.co.uk",
        "brent@itsson.co.uk",
        "brent@itsystemsolutions.co.uk"
    };

    private static readonly HashSet<string> ExcludedFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Sent Items",
        "Drafts",
        "Deleted Items",
        "Outbox",
        "Junk Email"
    };

    private readonly IConfiguration _configuration;
    private readonly ILogger<PdfFormEmailProcessor> _logger;

    public PdfFormEmailProcessor(IConfiguration configuration, ILogger<PdfFormEmailProcessor> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    public async Task ProcessAsync(CancellationToken cancellationToken)
    {
        var storageConnection = Setting("AzureWebJobsStorage") ?? Setting("AttachmentStorage__ConnectionString");
        BlobLeaseClient? lease = null;
        string? leaseId = null;
        BlobContainerClient? container = null;

        if (!string.IsNullOrWhiteSpace(storageConnection))
        {
            container = new BlobContainerClient(storageConnection, LockContainer);
            await container.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
            var lockBlob = container.GetBlobClient(LockBlob);
            if (!await lockBlob.ExistsAsync(cancellationToken))
            {
                try
                {
                    await lockBlob.UploadAsync(BinaryData.FromString("lock"), overwrite: false, cancellationToken);
                }
                catch (RequestFailedException ex) when (ex.Status == 409)
                {
                    // Another instance created the lock blob.
                }
            }

            lease = lockBlob.GetBlobLeaseClient();
            try
            {
                var acquired = await lease.AcquireAsync(TimeSpan.FromSeconds(60), cancellationToken: cancellationToken);
                leaseId = acquired.Value.LeaseId;
            }
            catch (RequestFailedException ex) when (ex.Status == 409)
            {
                _logger.LogInformation("PDF form email processing is already running. Skipping this run.");
                return;
            }
        }

        using var renewal = leaseId is null || lease is null
            ? null
            : new Timer(
                async _ =>
                {
                    try
                    {
                        await lease.RenewAsync(cancellationToken: CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Could not renew the PDF form processing lease.");
                    }
                },
                null,
                TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(30));

        try
        {
            await ProcessMailboxAsync(container, cancellationToken);
        }
        finally
        {
            renewal?.Dispose();
            if (lease is not null && leaseId is not null)
            {
                try
                {
                    await lease.ReleaseAsync(cancellationToken: CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not release the PDF form processing lease.");
                }
            }
        }
    }

    private async Task ProcessMailboxAsync(BlobContainerClient? container, CancellationToken cancellationToken)
    {
        var tenantId = Required("Graph__TenantId", "Graph:TenantId");
        var clientId = Required("Graph__ClientId", "Graph:ClientId");
        var clientSecret = Required("Graph__ClientSecret", "Graph:ClientSecret");
        var mailbox = (Setting("PdfForm__MailboxUser") ?? Setting("Graph__MailboxUser") ?? DefaultMailbox).Trim();
        var senders = AllowedSenders();
        var cutoff = await ResolveCutoffAsync(container, cancellationToken);

        var credential = new ClientSecretCredential(tenantId, clientId, clientSecret);
        var graphClient = new GraphServiceClient(credential, new[] { "https://graph.microsoft.com/.default" });

        var excludedFolders = await ExcludedFolderIdsAsync(graphClient, mailbox, cancellationToken);
        var messages = await CandidateMessagesAsync(graphClient, mailbox, senders, cutoff, cancellationToken);

        _logger.LogInformation(
            "PDF form email check for {Mailbox}: {Count} message(s) from allowed senders received since {Cutoff:u}.",
            mailbox,
            messages.Count,
            cutoff);

        foreach (var message in messages.OrderBy(item => item.ReceivedDateTime))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(message.Id) || message.IsDraft == true)
            {
                continue;
            }

            if (message.ParentFolderId is not null && excludedFolders.Contains(message.ParentFolderId))
            {
                continue;
            }

            var sender = message.From?.EmailAddress?.Address?.Trim() ?? "";
            if (!senders.Contains(sender))
            {
                continue;
            }

            if (HasCategory(message, CompletedCategory) || HasCategory(message, FailedCategory))
            {
                continue;
            }

            try
            {
                await ProcessMessageAsync(graphClient, mailbox, message, sender, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Failed to process PDF form email {MessageId} from {Sender}, subject '{Subject}'.",
                    message.Id,
                    sender,
                    message.Subject);
            }
        }
    }

    private async Task ProcessMessageAsync(
        GraphServiceClient graphClient,
        string mailbox,
        Message message,
        string sender,
        CancellationToken cancellationToken)
    {
        var attachments = await graphClient.Users[mailbox].Messages[message.Id!]
            .Attachments
            .GetAsync(cfg =>
            {
                cfg.QueryParameters.Select = new[] { "id", "name", "contentType", "size", "isInline" };
            }, cancellationToken);

        var files = (attachments?.Value ?? new List<Attachment>())
            .OfType<FileAttachment>()
            .Where(file => file.IsInline != true && !string.IsNullOrWhiteSpace(file.Name))
            .ToList();

        var source = files.FirstOrDefault(file => IsSourceName(file.Name!) && HasExtension(file.Name!, ".pdf"));
        var answers = files.FirstOrDefault(file => IsAnswersName(file.Name!) && HasExtension(file.Name!, ".xlsx"));

        var hasSourcePrefix = files.Any(file => IsSourceName(file.Name!));
        var hasAnswersPrefix = files.Any(file => IsAnswersName(file.Name!));

        if (source is null || answers is null)
        {
            if (hasSourcePrefix || hasAnswersPrefix)
            {
                var reason = source is null && answers is null
                    ? "The source attachment must be a PDF whose name begins with Source or src, and the answers attachment must be an .xlsx workbook whose name begins with Answers."
                    : source is null
                        ? "The email is missing a PDF attachment whose name begins with Source or src."
                        : "The email is missing an .xlsx attachment whose name begins with Answers.";
                await ReplyWithFailureAsync(graphClient, mailbox, message, sender, reason, cancellationToken);
            }

            return;
        }

        if (await AlreadyRepliedAsync(graphClient, mailbox, message, cancellationToken))
        {
            _logger.LogInformation(
                "A reply for PDF form email {MessageId} is already in Sent Items. Marking it completed.",
                message.Id);
            await SetCategoryAsync(graphClient, mailbox, message, CompletedCategory, cancellationToken);
            return;
        }

        await SetCategoryAsync(graphClient, mailbox, message, ProcessingCategory, cancellationToken);

        byte[] sourceBytes;
        byte[] answerBytes;
        try
        {
            sourceBytes = await DownloadAttachmentAsync(graphClient, mailbox, message.Id!, source, cancellationToken);
            answerBytes = await DownloadAttachmentAsync(graphClient, mailbox, message.Id!, answers, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not download attachments for PDF form email {MessageId}.", message.Id);
            throw;
        }

        PdfFormCompletionResult result;
        try
        {
            result = PdfFormFiller.Complete(sourceBytes, answerBytes);
            if (result.FilledCount == 0)
            {
                throw new InvalidOperationException("None of the Excel answers could be matched to a field on the PDF.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "PDF completion failed for email {MessageId}.", message.Id);
            await ReplyWithFailureAsync(
                graphClient,
                mailbox,
                message,
                sender,
                $"The form could not be completed from '{source.Name}' and '{answers.Name}'. {ex.Message}",
                cancellationToken);
            return;
        }

        var outputName = Path.GetFileNameWithoutExtension(source.Name) + CompletedSuffix;
        var body = new StringBuilder()
            .AppendLine(Greeting(message))
            .AppendLine()
            .AppendLine($"Please find the completed PDF form attached: {outputName}.")
            .AppendLine()
            .AppendLine($"Source: {source.Name}")
            .AppendLine($"Answers: {answers.Name}")
            .AppendLine($"Answers written: {result.FilledCount}")
            .ToString();

        if (result.UnmatchedCount > 0)
        {
            var unmatched = result.Actions
                .Where(action => action.Status == "unmatched")
                .Select(action => action.ExcelLabel)
                .Where(label => !string.IsNullOrWhiteSpace(label));
            body += Environment.NewLine + "Excel answers that could not be matched: " + string.Join("; ", unmatched);
        }

        await SendReplyAsync(
            graphClient,
            mailbox,
            message,
            sender,
            body,
            new FileAttachment
            {
                OdataType = "#microsoft.graph.fileAttachment",
                Name = outputName,
                ContentType = "application/pdf",
                ContentBytes = result.PdfBytes
            },
            cancellationToken);

        await SetCategoryAsync(graphClient, mailbox, message, CompletedCategory, cancellationToken);
        _logger.LogInformation(
            "Replied to {Sender} with {OutputName} for email {MessageId}. Filled {Filled}, unmatched {Unmatched}.",
            sender,
            outputName,
            message.Id,
            result.FilledCount,
            result.UnmatchedCount);
    }

    private async Task ReplyWithFailureAsync(
        GraphServiceClient graphClient,
        string mailbox,
        Message message,
        string sender,
        string reason,
        CancellationToken cancellationToken)
    {
        if (await AlreadyRepliedAsync(graphClient, mailbox, message, cancellationToken))
        {
            await SetCategoryAsync(graphClient, mailbox, message, FailedCategory, cancellationToken);
            return;
        }

        var body = $"{Greeting(message)}{Environment.NewLine}{Environment.NewLine}{FailureMarker}{Environment.NewLine}{reason}";
        await SendReplyAsync(graphClient, mailbox, message, sender, body, null, cancellationToken);
        await SetCategoryAsync(graphClient, mailbox, message, FailedCategory, cancellationToken);
        _logger.LogWarning("Sent a PDF form failure reply to {Sender} for email {MessageId}: {Reason}", sender, message.Id, reason);
    }

    private static async Task SendReplyAsync(
        GraphServiceClient graphClient,
        string mailbox,
        Message message,
        string sender,
        string body,
        FileAttachment? attachment,
        CancellationToken cancellationToken)
    {
        var draft = await graphClient.Users[mailbox].Messages[message.Id!]
            .CreateReply
            .PostAsync(new CreateReplyPostRequestBody { Comment = body }, cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException("Microsoft Graph did not create a reply draft.");

        if (string.IsNullOrWhiteSpace(draft.Id))
        {
            throw new InvalidOperationException("The reply draft has no message ID.");
        }

        try
        {
            var recipient = new Recipient
            {
                EmailAddress = new EmailAddress { Address = sender }
            };

            await graphClient.Users[mailbox].Messages[draft.Id].PatchAsync(
                new Message
                {
                    ToRecipients = new List<Recipient> { recipient },
                    CcRecipients = new List<Recipient>(),
                    BccRecipients = new List<Recipient>()
                },
                cancellationToken: cancellationToken);

            if (attachment is not null)
            {
                await graphClient.Users[mailbox].Messages[draft.Id].Attachments
                    .PostAsync(attachment, cancellationToken: cancellationToken);
            }

            await graphClient.Users[mailbox].Messages[draft.Id].Send
                .PostAsync(cancellationToken: cancellationToken);
        }
        catch
        {
            try
            {
                await graphClient.Users[mailbox].Messages[draft.Id].DeleteAsync(cancellationToken: CancellationToken.None);
            }
            catch
            {
                // The draft may already have been sent or removed.
            }

            throw;
        }
    }

    private static async Task<bool> AlreadyRepliedAsync(
        GraphServiceClient graphClient,
        string mailbox,
        Message message,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(message.ConversationId))
        {
            return false;
        }

        var conversationId = message.ConversationId.Replace("'", "''");
        var sent = await graphClient.Users[mailbox].MailFolders["sentitems"].Messages
            .GetAsync(cfg =>
            {
                cfg.QueryParameters.Filter = $"conversationId eq '{conversationId}'";
                cfg.QueryParameters.Select = new[] { "id", "subject", "sentDateTime", "hasAttachments", "bodyPreview" };
                cfg.QueryParameters.Top = 25;
            }, cancellationToken);

        foreach (var item in sent?.Value ?? new List<Message>())
        {
            if (message.ReceivedDateTime is not null &&
                item.SentDateTime is not null &&
                item.SentDateTime < message.ReceivedDateTime)
            {
                continue;
            }

            if (item.BodyPreview?.Contains(FailureMarker, StringComparison.OrdinalIgnoreCase) == true)
            {
                return true;
            }

            if (item.HasAttachments != true || string.IsNullOrWhiteSpace(item.Id))
            {
                continue;
            }

            var attachments = await graphClient.Users[mailbox].Messages[item.Id].Attachments
                .GetAsync(cfg => cfg.QueryParameters.Select = new[] { "name" }, cancellationToken);
            if (attachments?.Value?.Any(file =>
                    file.Name?.EndsWith(CompletedSuffix, StringComparison.OrdinalIgnoreCase) == true) == true)
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<byte[]> DownloadAttachmentAsync(
        GraphServiceClient graphClient,
        string mailbox,
        string messageId,
        FileAttachment attachment,
        CancellationToken cancellationToken)
    {
        if (attachment.ContentBytes is { Length: > 0 })
        {
            return attachment.ContentBytes;
        }

        var full = await graphClient.Users[mailbox].Messages[messageId].Attachments[attachment.Id!]
            .GetAsync(cancellationToken: cancellationToken);
        if (full is FileAttachment file && file.ContentBytes is { Length: > 0 })
        {
            return file.ContentBytes;
        }

        throw new InvalidOperationException($"Attachment '{attachment.Name}' has no file content.");
    }

    private static async Task SetCategoryAsync(
        GraphServiceClient graphClient,
        string mailbox,
        Message message,
        string category,
        CancellationToken cancellationToken)
    {
        var current = await graphClient.Users[mailbox].Messages[message.Id!]
            .GetAsync(cfg => cfg.QueryParameters.Select = new[] { "id", "categories" }, cancellationToken);
        var categories = current?.Categories?.ToList() ?? message.Categories?.ToList() ?? new List<string>();
        categories.RemoveAll(item =>
            item.Equals(ProcessingCategory, StringComparison.OrdinalIgnoreCase) ||
            item.Equals(CompletedCategory, StringComparison.OrdinalIgnoreCase) ||
            item.Equals(FailedCategory, StringComparison.OrdinalIgnoreCase));
        categories.Add(category);

        await graphClient.Users[mailbox].Messages[message.Id!].PatchAsync(
            new Message { Categories = categories },
            cancellationToken: cancellationToken);
        message.Categories = categories;
    }

    private async Task<List<Message>> CandidateMessagesAsync(
        GraphServiceClient graphClient,
        string mailbox,
        HashSet<string> senders,
        DateTimeOffset cutoff,
        CancellationToken cancellationToken)
    {
        var senderFilter = string.Join(
            " or ",
            senders.Select(sender => $"from/emailAddress/address eq '{sender.Replace("'", "''")}'"));
        var filter =
            $"receivedDateTime ge {cutoff.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)} and hasAttachments eq true and ({senderFilter})";

        var result = new List<Message>();
        var page = await graphClient.Users[mailbox].Messages.GetAsync(cfg =>
        {
            cfg.QueryParameters.Filter = filter;
            cfg.QueryParameters.Select = new[]
            {
                "id", "subject", "from", "receivedDateTime", "hasAttachments", "isDraft",
                "categories", "parentFolderId", "conversationId"
            };
            cfg.QueryParameters.Top = 50;
        }, cancellationToken);

        while (page is not null)
        {
            if (page.Value is not null)
            {
                result.AddRange(page.Value);
            }

            if (string.IsNullOrEmpty(page.OdataNextLink))
            {
                break;
            }

            page = await graphClient.Users[mailbox].Messages
                .WithUrl(page.OdataNextLink)
                .GetAsync(cancellationToken: cancellationToken);
        }

        return result;
    }

    private static async Task<HashSet<string>> ExcludedFolderIdsAsync(
        GraphServiceClient graphClient,
        string mailbox,
        CancellationToken cancellationToken)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var folders = await graphClient.Users[mailbox].MailFolders.GetAsync(cfg =>
        {
            cfg.QueryParameters.Select = new[] { "id", "displayName" };
            cfg.QueryParameters.Top = 100;
            cfg.QueryParameters.IncludeHiddenFolders = "true";
        }, cancellationToken);

        foreach (var folder in folders?.Value ?? new List<MailFolder>())
        {
            if (folder.Id is not null &&
                folder.DisplayName is not null &&
                ExcludedFolderNames.Contains(folder.DisplayName))
            {
                ids.Add(folder.Id);
            }
        }

        return ids;
    }

    private async Task<DateTimeOffset> ResolveCutoffAsync(
        BlobContainerClient? container,
        CancellationToken cancellationToken)
    {
        var configured = Setting("PdfForm__ProcessFromUtc");
        if (!string.IsNullOrWhiteSpace(configured) &&
            DateTimeOffset.TryParse(
                configured,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            return parsed;
        }

        if (container is not null)
        {
            var blob = container.GetBlobClient(CutoffBlob);
            if (await blob.ExistsAsync(cancellationToken))
            {
                var content = await blob.DownloadContentAsync(cancellationToken);
                if (DateTimeOffset.TryParse(
                        content.Value.Content.ToString().Trim(),
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                        out var stored))
                {
                    return stored;
                }
            }

            var now = DateTimeOffset.UtcNow;
            try
            {
                await blob.UploadAsync(
                    BinaryData.FromString(now.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)),
                    overwrite: false,
                    cancellationToken);
                return now;
            }
            catch (RequestFailedException ex) when (ex.Status == 409)
            {
                var content = await blob.DownloadContentAsync(cancellationToken);
                if (DateTimeOffset.TryParse(
                        content.Value.Content.ToString().Trim(),
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                        out var stored))
                {
                    return stored;
                }
            }
        }

        _logger.LogWarning("No PDF form processing start time is stored. Only messages received from now on will be processed.");
        return DateTimeOffset.UtcNow;
    }

    private HashSet<string> AllowedSenders()
    {
        var configured = Setting("PdfForm__AllowedSenders");
        var values = string.IsNullOrWhiteSpace(configured)
            ? DefaultSenders
            : configured.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return new HashSet<string>(values, StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsSourceName(string name)
    {
        var file = Path.GetFileName(name).Trim();
        return file.StartsWith("source", StringComparison.OrdinalIgnoreCase) ||
               file.StartsWith("src", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAnswersName(string name)
    {
        return Path.GetFileName(name).Trim().StartsWith("answers", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasExtension(string name, string extension)
    {
        return Path.GetExtension(name).Equals(extension, StringComparison.OrdinalIgnoreCase);
    }

    private static string Greeting(Message message)
    {
        var name = message.From?.EmailAddress?.Name?.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Contains('@'))
        {
            return "Hello,";
        }

        var first = name.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        return $"Hi {first},";
    }

    private static bool HasCategory(Message message, string category)
    {
        return message.Categories?.Any(item => item.Equals(category, StringComparison.OrdinalIgnoreCase)) == true;
    }

    private string? Setting(string name)
    {
        var value = _configuration[name];
        if (string.IsNullOrWhiteSpace(value))
        {
            value = _configuration[name.Replace("__", ":")];
        }

        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private string Required(params string[] names)
    {
        foreach (var name in names)
        {
            var value = Setting(name);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        throw new InvalidOperationException($"Required configuration is missing: {string.Join(" or ", names)}.");
    }
}
