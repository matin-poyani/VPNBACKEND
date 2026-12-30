using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;
using WeaveNode.Models;

namespace WeaveNode.Services
{
    public class TelegramSubscriptionPublisher
    {
        private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(60) };

        private readonly ITelegramBotClient? _bot;
        private readonly string _chatId;
        private readonly string _channel;
        private readonly string _subUrl;

        private const int MaxMessageLength = 3800;
        private const int ShowcaseCount = 25;
        private const int MaxRetryAttempts = 3;
        private const string ConfigMessageFormatVersion = "config-v2";
        private const string ConfigMessageSeparator = "\n\n";
        private const string MessageStateFile = ".telegram-message-ids.json";

        private sealed class TelegramMessageState
        {
            public string ChatId { get; set; } = "";
            public List<int> MessageIds { get; set; } = new();
            public Dictionary<int, string> UndeletableMessages { get; set; } = new();
            public Dictionary<string, int> ConfigMessageIds { get; set; } = new(StringComparer.Ordinal);
        }

        private enum MessageDeleteResult
        {
            Deleted,
            AlreadyMissing,
            Undeletable,
            Failed
        }

        private enum ConfigMessageEditResult
        {
            Updated,
            Unchanged,
            AlreadyMissing,
            Undeletable,
            Failed
        }

        public TelegramSubscriptionPublisher()
            : this(TelegramBotConfiguration.Token, TelegramBotConfiguration.ChatId,
                   TelegramBotConfiguration.ChannelHandle, TelegramBotConfiguration.AllConfigurationsUrl) { }

        public TelegramSubscriptionPublisher(string? botToken, string? chatId, string channel, string subUrl)
        {
            _chatId  = TelegramBotConfiguration.NormalizeChatTarget(chatId)?.Trim() ?? "";
            _channel = channel?.Trim() ?? "";
            _subUrl  = subUrl?.Trim() ?? "";

            if (!string.IsNullOrWhiteSpace(botToken) && !string.IsNullOrWhiteSpace(_chatId))
                _bot = new TelegramBotClient(botToken.Trim(), SharedHttp);
        }

        public bool IsConfigured => _bot is not null && !string.IsNullOrWhiteSpace(_chatId);

        public async Task<bool> VerifyAsync(CancellationToken ct = default)
        {
            if (!IsConfigured)
            {
                Console.WriteLine("[Telegram] تنظیمات TELEGRAM_BOT_TOKEN یا TELEGRAM_CHAT_ID وجود ندارد.");
                return false;
            }

            try
            {
                var me = await GetBot().GetMe(ct);
                var resolvedChatId = await ResolveChatTargetAsync(_chatId, ct);
                if (string.IsNullOrWhiteSpace(resolvedChatId))
                {
                    Console.WriteLine("[Telegram] ✗ نام کانال/URL معتبر نیست و نمی‌توان آن را به chat ID تبدیل کرد.");
                    return false;
                }

                var chat = await GetBot().GetChat(resolvedChatId, ct);
                Console.WriteLine($"[Telegram] ✓ @{me.Username} متصل شد → {chat.Title ?? resolvedChatId}");
                return true;
            }
            catch (ApiRequestException ex) when (ex.ErrorCode is 401)
            {
                Console.WriteLine("[Telegram] ✗ توکن نامعتبر (401). یک توکن جدید بگیر.");
                return false;
            }
            catch (ApiRequestException ex) when (ex.ErrorCode is 400 or 403)
            {
                Console.WriteLine($"[Telegram] ✗ دسترسی به کانال تنظیم‌شده نیست ({ex.ErrorCode}). " +
                                  "ربات را ادمین کانال کن.");
                return false;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Telegram] ✗ خطا: {ex.GetType().Name}");
                return false;
            }
        }

        public async Task<bool> PublishAsync(
            List<VpnNode> nodes,
            CancellationToken ct = default,
            bool includeHealthStatus = false)
        {
            return await PublishAsync(
                nodes,
                ct,
                includeHealthStatus,
                totalSources: 0,
                totalNodes: nodes?.Count ?? 0);
        }

        internal async Task<bool> PublishAsync(
            List<VpnNode> nodes,
            CancellationToken ct,
            bool includeHealthStatus,
            int totalSources,
            int totalNodes)
        {
            if (!IsConfigured || nodes is null)
            {
                Console.WriteLine("[Telegram] تنظیمات انتشار معتبر نیست.");
                return false;
            }

            var resolvedChatId = await ResolveChatTargetAsync(_chatId, ct);
            if (string.IsNullOrWhiteSpace(resolvedChatId))
            {
                Console.WriteLine("[Telegram] ✗ کانال هدف قابل‌حل نیست؛ ارسال قطع شد.");
                return false;
            }

            var messageState = await LoadMessageStateAsync(resolvedChatId);
            if (messageState is null)
            {
                Console.WriteLine("[Telegram] ✗ فایل شناسهٔ پیام‌ها خراب یا ناخواناست؛ برای جلوگیری از ارسال تکراری انتشار متوقف شد.");
                return false;
            }

            if (!string.Equals(messageState.ChatId, resolvedChatId, StringComparison.Ordinal))
            {
                Console.WriteLine("[Telegram] ✗ شناسهٔ کانال با وضعیت پیام‌های ذخیره‌شده فرق دارد؛ انتشار متوقف شد.");
                return false;
            }

            messageState.MessageIds ??= new List<int>();
            messageState.UndeletableMessages ??= new Dictionary<int, string>();
            messageState.ConfigMessageIds ??= new Dictionary<string, int>(StringComparer.Ordinal);

            // Replace the previous run's summary and documents; config posts are reconciled separately.
            foreach (var messageId in messageState.MessageIds.ToList())
            {
                var deletion = await DeleteMessageIfPresentAsync(
                    resolvedChatId, messageId, messageState, ct);
                if (deletion == MessageDeleteResult.Failed)
                    return false;

                if (deletion is MessageDeleteResult.Deleted or MessageDeleteResult.AlreadyMissing)
                {
                    messageState.MessageIds.Remove(messageId);
                    messageState.UndeletableMessages.Remove(messageId);
                }

                if (!await SaveMessageStateAsync(messageState))
                    return false;
            }

            var ordered = nodes
                .GroupBy(node => node.GetDeduplicationKey(), StringComparer.Ordinal)
                .Select(group => group.First())
                .OrderByDescending(node => node.IsAlive)
                .ThenBy(node => node.PingMs)
                .ToList();

            var nodesByKey = ordered.ToDictionary(
                node => GetMessageStateKey(node, includeHealthStatus),
                StringComparer.Ordinal);

            foreach (var messageGroup in messageState.ConfigMessageIds
                         .GroupBy(entry => entry.Value)
                         .ToList())
            {
                if (messageState.UndeletableMessages.ContainsKey(messageGroup.Key))
                    continue;

                var existingKeys = messageGroup.Select(entry => entry.Key).ToList();
                var currentNodes = existingKeys
                    .Where(nodesByKey.ContainsKey)
                    .Select(key => nodesByKey[key])
                    .ToList();

                if (currentNodes.Count == 0)
                {
                    var deletion = await DeleteMessageIfPresentAsync(
                        resolvedChatId, messageGroup.Key, messageState, ct);
                    if (deletion == MessageDeleteResult.Failed)
                        return false;

                    if (deletion == MessageDeleteResult.Undeletable)
                    {
                        if (!await SaveMessageStateAsync(messageState))
                            return false;
                        continue;
                    }
                }
                else if (currentNodes.Count != existingKeys.Count)
                {
                    var updatedText = string.Join(
                        ConfigMessageSeparator,
                        currentNodes.Select(node => BuildConfigText(node, includeHealthStatus)));
                    var editResult = await EditConfigMessageAsync(
                        messageGroup.Key, updatedText, resolvedChatId, messageState, ct);
                    if (editResult == ConfigMessageEditResult.Failed)
                        return false;

                    if (editResult == ConfigMessageEditResult.Undeletable)
                    {
                        if (!await SaveMessageStateAsync(messageState))
                            return false;
                        continue;
                    }

                    if (editResult == ConfigMessageEditResult.AlreadyMissing)
                    {
                        foreach (var key in existingKeys)
                            messageState.ConfigMessageIds.Remove(key);
                        messageState.UndeletableMessages.Remove(messageGroup.Key);

                        if (!await SaveMessageStateAsync(messageState))
                            return false;
                        continue;
                    }
                }

                if (currentNodes.Count != existingKeys.Count)
                {
                    foreach (var key in existingKeys)
                        messageState.ConfigMessageIds.Remove(key);

                    foreach (var node in currentNodes)
                        messageState.ConfigMessageIds[GetMessageStateKey(node, includeHealthStatus)] =
                            messageGroup.Key;

                    if (!await SaveMessageStateAsync(messageState))
                        return false;
                }
            }

            var newConfigs = ordered
                .Select(node => (Node: node, Key: GetMessageStateKey(node, includeHealthStatus)))
                .Where(config => !messageState.ConfigMessageIds.ContainsKey(config.Key))
                .Select(config => (config.Node, config.Key, Text: BuildConfigText(config.Node, includeHealthStatus)))
                .ToList();

            var configBatches = CreateConfigBatches(newConfigs);
            if (configBatches is null)
                return false;

            foreach (var batch in configBatches)
            {
                if (!await SendConfigBatchAsync(batch, resolvedChatId, messageState, ct))
                    return false;
            }

            if (ordered.Count == 0)
            {
                Console.WriteLine("[Telegram] ✓ پیام‌های سرورهای قبلی حذف شدند؛ سرور سالمی برای انتشار وجود ندارد.");
                return true;
            }

            var summary = BuildPost(ordered, totalSources, totalNodes);
            if (!await SendTrackedAsync(
                    () => GetBot().SendMessage(
                        chatId: resolvedChatId,
                        text: summary,
                        parseMode: ParseMode.Html,
                        linkPreviewOptions: new LinkPreviewOptions { IsDisabled = true },
                        replyMarkup: BuildButtons(),
                        cancellationToken: ct),
                    "پست خلاصه", resolvedChatId, messageState, ct))
                return false;

            await Task.Delay(2000, ct);
            if (!await SendFileAsync(
                    "subscriptions/all-configs.txt",
                    $"📥 سابسکریپشن یکپارچه ({ordered.Count} سرور)\n{EscapeHtml(_channel)}",
                    resolvedChatId, messageState, ct))
                return false;

            await Task.Delay(1500, ct);
            if (!await SendFileAsync(
                    "my-sub.txt",
                    $"📥 فایل سابسکریپشن ({ordered.Count} سرور)\n{EscapeHtml(_channel)}",
                    resolvedChatId, messageState, ct))
                return false;

            await Task.Delay(1500, ct);
            if (!await SendFileAsync(
                    "valid-servers.txt",
                    $"📄 لیست کامل کانفیگ‌های سالم\n{EscapeHtml(_channel)}",
                    resolvedChatId, messageState, ct))
                return false;

            Console.WriteLine($"[Telegram] ✓ همگام‌سازی کامل شد؛ کانفیگ‌های سالم: {ordered.Count}");
            return true;
        }

        private string BuildPost(List<VpnNode> nodes, int totalSources, int totalNodes)
        {
            var localTime = DateTime.UtcNow.AddMinutes(210);
            var protocols = nodes
                .GroupBy(node => node.Protocol)
                .OrderByDescending(group => group.Count())
                .Select(group => $"{group.Key} ({group.Count()})");

            var bestPing = nodes.Min(node => node.PingMs);
            var post = new StringBuilder();
            post.AppendLine("⚡️ <b>کانفیگ‌های تست‌شده و سالم</b>");
            post.AppendLine($"🕒 {localTime:yyyy/MM/dd HH:mm} (تهران)");
            post.AppendLine();
            var sourceCountText = totalSources > 0 ? $" ({totalSources} منبع)" : "";
            post.AppendLine($"✅ سالم: <b>{nodes.Count}</b> / {totalNodes} کانفیگ{sourceCountText}");
            post.AppendLine($"🚀 بهترین پینگ: <b>{bestPing}ms</b>");
            post.AppendLine($"🔐 {EscapeHtml(string.Join(" · ", protocols))}");
            post.AppendLine();
            post.AppendLine("🔗 <b>سابسکریپشن (خودکار آپدیت):</b>");
            post.AppendLine(
                $"<pre>{EscapeHtml(_subUrl)}\n{EscapeHtml(TelegramBotConfiguration.SubscriptionUrl)}\n" +
                $"{EscapeHtml(TelegramBotConfiguration.ValidServersUrl)}\n" +
                $"{EscapeHtml(TelegramBotConfiguration.ServersValidUrl)}</pre>");
            post.AppendLine($"👇 <b>{Math.Min(ShowcaseCount, nodes.Count)} نمونه (برای کپی ضربه بزنید):</b>");
            post.Append("<blockquote expandable>");

            var budget = MaxMessageLength - post.Length - 300;
            var sampleCount = 0;
            foreach (var node in nodes.Take(ShowcaseCount))
            {
                var label = node.BuildTelegramLabel(_channel);
                var line = $"<b>{EscapeHtml(label)}</b>\n<code>{EscapeHtml(Truncate(node.OriginalLink, 1200))}</code>\n\n";
                if (line.Length > budget)
                    break;

                post.Append(line);
                budget -= line.Length;
                sampleCount++;
            }

            post.AppendLine("</blockquote>");
            post.AppendLine();
            post.AppendLine("💡 روی کانفیگ‌ها بزنید تا کپی شود، سپس توی V2rayNG یا Streisand وارد کنید.");
            post.Append($"\n📢 {EscapeHtml(_channel)}");
            Console.WriteLine($"[Telegram] پست آماده: {sampleCount} نمونه");
            return post.ToString();
        }

        private InlineKeyboardMarkup BuildButtons()
        {
            var handle = _channel.TrimStart('@');
            var text = Uri.EscapeDataString("کانفیگ‌های VPN سالم ۲۴/۷ 👇");
            var subscriptionLinks =
                $"{_subUrl}\n{TelegramBotConfiguration.SubscriptionUrl}\n" +
                $"{TelegramBotConfiguration.ValidServersUrl}\n{TelegramBotConfiguration.ServersValidUrl}";

            return new InlineKeyboardMarkup(new[]
            {
                new[]
                {
                    InlineKeyboardButton.WithCopyText(
                        "📋 کپی هر دو لینک سابسکریپشن",
                        new CopyTextButton { Text = subscriptionLinks })
                },
                new[] { InlineKeyboardButton.WithUrl("📢 عضویت", $"https://t.me/{handle}") },
                new[]
                {
                    InlineKeyboardButton.WithUrl("🤖 ربات", TelegramBotConfiguration.BotLink),
                    InlineKeyboardButton.WithUrl("↗️ اشتراک", $"https://t.me/share/url?url=https://t.me/{handle}&text={text}")
                }
            });
        }

        private static string Truncate(string? value, int maxLength) =>
            string.IsNullOrEmpty(value) ? "" : value.Length <= maxLength ? value : value[..maxLength] + "...";

        private static string GetMessageStateKey(VpnNode node, bool includeHealthStatus) =>
            includeHealthStatus
                ? $"{ConfigMessageFormatVersion}|{node.GetDeduplicationKey()}|{(node.IsAlive ? "healthy" : "unhealthy")}"
                : $"{ConfigMessageFormatVersion}|{node.GetDeduplicationKey()}";

        private string BuildConfigText(VpnNode node, bool includeHealthStatus)
        {
            var label = EscapeHtml(node.BuildTelegramLabel(_channel));
            var link = EscapeHtml(node.OriginalLink);
            var status = includeHealthStatus ? $" · {(node.IsAlive ? "✅ سالم" : "❌ ناموفق")}" : "";
            return $"<b>{label}{status}</b>\n<code>{link}</code>";
        }

        private static List<List<(VpnNode Node, string Key, string Text)>>? CreateConfigBatches(
            List<(VpnNode Node, string Key, string Text)> configs)
        {
            var batches = new List<List<(VpnNode Node, string Key, string Text)>>();
            var batch = new List<(VpnNode Node, string Key, string Text)>();
            var batchLength = 0;

            foreach (var config in configs)
            {
                if (config.Text.Length > MaxMessageLength)
                {
                    Console.WriteLine(
                        $"[Telegram] ✗ طول پیام کانفیگ از حد مجاز بیشتر است؛ ارسال نشد: " +
                        $"{config.Node.Protocol} {config.Node.Address}:{config.Node.Port}");
                    return null;
                }

                var addedLength = config.Text.Length +
                    (batch.Count == 0 ? 0 : ConfigMessageSeparator.Length);
                if (batch.Count > 0 && batchLength + addedLength > MaxMessageLength)
                {
                    batches.Add(batch);
                    batch = new List<(VpnNode Node, string Key, string Text)>();
                    batchLength = 0;
                    addedLength = config.Text.Length;
                }

                batch.Add(config);
                batchLength += addedLength;
            }

            if (batch.Count > 0)
                batches.Add(batch);

            return batches;
        }

        private async Task<ConfigMessageEditResult> EditConfigMessageAsync(
            int messageId,
            string text,
            string resolvedChatId,
            TelegramMessageState messageState,
            CancellationToken ct)
        {
            for (var attempt = 1; attempt <= MaxRetryAttempts; attempt++)
            {
                try
                {
                    await GetBot().EditMessageText(
                        chatId: resolvedChatId,
                        messageId: messageId,
                        text: text,
                        parseMode: ParseMode.Html,
                        linkPreviewOptions: new LinkPreviewOptions { IsDisabled = true },
                        cancellationToken: ct);
                    return ConfigMessageEditResult.Updated;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (ApiRequestException ex) when (
                    ex.ErrorCode == 400 &&
                    ex.Message.Contains("message is not modified", StringComparison.OrdinalIgnoreCase))
                {
                    return ConfigMessageEditResult.Unchanged;
                }
                catch (ApiRequestException ex) when (
                    ex.ErrorCode == 400 &&
                    ex.Message.Contains("message to edit not found", StringComparison.OrdinalIgnoreCase))
                {
                    return ConfigMessageEditResult.AlreadyMissing;
                }
                catch (ApiRequestException ex) when (ex.ErrorCode == 429 && attempt < MaxRetryAttempts)
                {
                    var wait = ex.Parameters?.RetryAfter ?? 5;
                    Console.WriteLine($"[Telegram] محدودیت نرخ ویرایش پیام؛ {wait}s صبر...");
                    await Task.Delay(TimeSpan.FromSeconds(wait + 1), ct);
                }
                catch (ApiRequestException ex)
                {
                    if (ex.ErrorCode == 400)
                    {
                        var error = GetSafeApiError(ex.Message);
                        messageState.UndeletableMessages[messageId] = error;
                        Console.WriteLine(
                            $"[Telegram] Warning: config message {messageId} cannot be edited " +
                            $"(API 400: {error}); retaining its tracked configs.");
                        return ConfigMessageEditResult.Undeletable;
                    }

                    Console.WriteLine($"[Telegram] ✗ به‌روزرسانی دستهٔ کانفیگ ناموفق بود (API {ex.ErrorCode}).");
                    return ConfigMessageEditResult.Failed;
                }
                catch (Exception ex)
                {
                    Console.WriteLine(
                        $"[Telegram] ✗ به‌روزرسانی دستهٔ کانفیگ ناموفق/نامشخص بود ({ex.GetType().Name}).");
                    return ConfigMessageEditResult.Failed;
                }
            }

            return ConfigMessageEditResult.Failed;
        }

        private async Task<bool> SendConfigBatchAsync(
            List<(VpnNode Node, string Key, string Text)> batch,
            string resolvedChatId,
            TelegramMessageState messageState,
            CancellationToken ct)
        {
            var text = string.Join(ConfigMessageSeparator, batch.Select(config => config.Text));
            var attempt = 0;
            while (attempt < MaxRetryAttempts)
            {
                try
                {
                    var message = await GetBot().SendMessage(
                        chatId: resolvedChatId,
                        text: text,
                        parseMode: ParseMode.Html,
                        linkPreviewOptions: new LinkPreviewOptions { IsDisabled = true },
                        cancellationToken: ct);

                    foreach (var config in batch)
                        messageState.ConfigMessageIds[config.Key] = message.MessageId;

                    if (!await SaveMessageStateAsync(messageState))
                    {
                        try { await GetBot().DeleteMessage(resolvedChatId, message.MessageId, ct); }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (ApiRequestException ex)
                        {
                            Console.WriteLine($"[Telegram] Cleanup deletion failed (API {ex.ErrorCode}).");
                        }

                        foreach (var config in batch)
                            messageState.ConfigMessageIds.Remove(config.Key);

                        Console.WriteLine("[Telegram] ✗ ذخیرهٔ شناسهٔ کانفیگ ناموفق بود؛ ارسال متوقف شد.");
                        return false;
                    }

                    Console.WriteLine($"[Telegram] ✓ دستهٔ کانفیگ جدید ارسال شد: {batch.Count} مورد");
                    return true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (ApiRequestException ex) when (ex.ErrorCode == 429)
                {
                    var wait = ex.Parameters?.RetryAfter ?? 5;
                    Console.WriteLine($"[Telegram] محدودیت نرخ؛ {wait}s صبر...");
                    await Task.Delay(TimeSpan.FromSeconds(wait + 1), ct);
                    attempt++;
                }
                catch (ApiRequestException ex)
                {
                    Console.WriteLine($"[Telegram] ✗ ارسال دستهٔ کانفیگ ناموفق بود (API {ex.ErrorCode}).");
                    return false;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Telegram] ✗ ارسال کانفیگ ناموفق/نامشخص بود ({ex.GetType().Name})؛ برای جلوگیری از ارسال تکراری دوباره تلاش نمی‌شود.");
                    return false;
                }
            }

            return false;
        }

        private async Task<bool> SendFileAsync(
            string path, string caption, string resolvedChatId, TelegramMessageState messageState, CancellationToken ct)
        {
            if (!File.Exists(path))
            {
                Console.WriteLine($"[Telegram] ✗ فایل موردنیاز پیدا نشد: {path}");
                return false;
            }

            return await SendTrackedAsync(async () =>
            {
                await using var stream = File.OpenRead(path);
                return await GetBot().SendDocument(
                    chatId: resolvedChatId,
                    document: InputFile.FromStream(stream, Path.GetFileName(path)),
                    caption: caption,
                    parseMode: ParseMode.Html,
                    cancellationToken: ct);
            }, $"فایل {Path.GetFileName(path)}", resolvedChatId, messageState, ct);
        }

        private async Task<bool> SendTrackedAsync(
            Func<Task<Message>> action,
            string label,
            string resolvedChatId,
            TelegramMessageState messageState,
            CancellationToken ct)
        {
            var attempt = 0;
            while (attempt < MaxRetryAttempts)
            {
                try
                {
                    var message = await action();
                    messageState.MessageIds.Add(message.MessageId);
                    if (!await SaveMessageStateAsync(messageState))
                    {
                        try { await GetBot().DeleteMessage(resolvedChatId, message.MessageId, ct); }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (ApiRequestException ex)
                        {
                            Console.WriteLine($"[Telegram] Cleanup deletion failed (API {ex.ErrorCode}).");
                        }

                        messageState.MessageIds.Remove(message.MessageId);
                        Console.WriteLine($"[Telegram] ✗ ذخیرهٔ شناسهٔ {label} ناموفق بود؛ انتشار متوقف شد.");
                        return false;
                    }

                    Console.WriteLine($"[Telegram] ✓ {label}");
                    return true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (ApiRequestException ex) when (ex.ErrorCode == 429)
                {
                    var wait = ex.Parameters?.RetryAfter ?? 5;
                    Console.WriteLine($"[Telegram] محدودیت نرخ؛ {wait}s صبر...");
                    await Task.Delay(TimeSpan.FromSeconds(wait + 1), ct);
                    attempt++;
                }
                catch (ApiRequestException ex)
                {
                    Console.WriteLine($"[Telegram] ✗ ارسال {label} ناموفق بود (API {ex.ErrorCode}).");
                    return false;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Telegram] ✗ ارسال {label} ناموفق/نامشخص بود ({ex.GetType().Name})؛ برای جلوگیری از ارسال تکراری دوباره تلاش نمی‌شود.");
                    return false;
                }
            }

            return false;
        }

        private async Task<MessageDeleteResult> DeleteMessageIfPresentAsync(
            string resolvedChatId,
            int messageId,
            TelegramMessageState messageState,
            CancellationToken ct)
        {
            if (messageState.UndeletableMessages.ContainsKey(messageId))
                return MessageDeleteResult.Undeletable;

            for (var attempt = 1; attempt <= MaxRetryAttempts; attempt++)
            {
                try
                {
                    await GetBot().DeleteMessage(resolvedChatId, messageId, ct);
                    return MessageDeleteResult.Deleted;
                }
                catch (ApiRequestException ex) when (
                    ex.ErrorCode == 400 &&
                    ex.Message.Contains("message to delete not found", StringComparison.OrdinalIgnoreCase))
                {
                    return MessageDeleteResult.AlreadyMissing;
                }
                catch (ApiRequestException ex) when (ex.ErrorCode == 400)
                {
                    var error = GetSafeApiError(ex.Message);
                    messageState.UndeletableMessages[messageId] = error;

                    Console.WriteLine(
                        $"[Telegram] Warning: message {messageId} cannot be deleted (API 400: " +
                        $"{error}); retaining its ID and continuing synchronization.");
                    return MessageDeleteResult.Undeletable;
                }
                catch (ApiRequestException ex) when (ex.ErrorCode == 429)
                {
                    if (attempt == MaxRetryAttempts)
                    {
                        Console.WriteLine($"[Telegram] Delete rate limit persisted for message {messageId}; synchronization stopped.");
                        return MessageDeleteResult.Failed;
                    }

                    var retryAfter = ex.Parameters?.RetryAfter ?? 5;
                    Console.WriteLine($"[Telegram] Delete rate limit; retrying message {messageId} after {retryAfter}s.");
                    await Task.Delay(TimeSpan.FromSeconds(retryAfter + 1), ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (ApiRequestException ex)
                {
                    Console.WriteLine(
                        $"[Telegram] Message {messageId} deletion failed (API {ex.ErrorCode}: " +
                        $"{GetSafeApiError(ex.Message)}); synchronization stopped.");
                    return MessageDeleteResult.Failed;
                }
                catch (Exception ex)
                {
                    Console.WriteLine(
                        $"[Telegram] Message {messageId} deletion failed ({ex.GetType().Name}); synchronization stopped.");
                    return MessageDeleteResult.Failed;
                }
            }

            return MessageDeleteResult.Failed;
        }

        private static string GetSafeApiError(string message)
        {
            var safeMessage = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
            return safeMessage.Length <= 200 ? safeMessage : safeMessage[..200];
        }

        private static async Task<TelegramMessageState?> LoadMessageStateAsync(string resolvedChatId)
        {
            if (!File.Exists(MessageStateFile))
                return new TelegramMessageState { ChatId = resolvedChatId };

            try
            {
                var json = await File.ReadAllTextAsync(MessageStateFile);
                return JsonSerializer.Deserialize<TelegramMessageState>(json);
            }
            catch
            {
                return null;
            }
        }

        private static async Task<bool> SaveMessageStateAsync(TelegramMessageState messageState)
        {
            var temporaryPath = MessageStateFile + ".tmp";
            try
            {
                await File.WriteAllTextAsync(temporaryPath, JsonSerializer.Serialize(messageState));
                File.Move(temporaryPath, MessageStateFile, overwrite: true);
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Telegram] ✗ ذخیرهٔ وضعیت پیام‌ها ناموفق بود: {ex.GetType().Name}");
                try { File.Delete(temporaryPath); }
                catch { }
                return false;
            }
        }

        private async Task<string?> ResolveChatTargetAsync(string? rawChatId, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(rawChatId))
                return null;

            var candidate = rawChatId.Trim();
            if (long.TryParse(candidate, out _))
                return candidate;

            if (candidate.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                candidate.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var uri = new Uri(candidate);
                    var username = uri.AbsolutePath.Trim('/');
                    if (!string.IsNullOrWhiteSpace(username))
                    {
                        Console.WriteLine($"[Telegram] resolving channel URL -> @{username}");
                        var chat = await GetBot().GetChat($"@{username}", ct);
                        return chat.Id.ToString();
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Telegram] failed to resolve URL chat target: {ex.GetType().Name}");
                }
            }

            if (candidate.StartsWith("@", StringComparison.Ordinal))
            {
                try
                {
                    Console.WriteLine($"[Telegram] resolving username -> {candidate}");
                    var chat = await GetBot().GetChat(candidate, ct);
                    return chat.Id.ToString();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Telegram] failed to resolve username target: {ex.GetType().Name}");
                }
            }

            return candidate;
        }

        private static string EscapeHtml(string? input) =>
            string.IsNullOrEmpty(input) ? "" :
            input
                .Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;");

        private ITelegramBotClient GetBot() =>
            _bot ?? throw new InvalidOperationException("Telegram client is not configured.");
    }
}