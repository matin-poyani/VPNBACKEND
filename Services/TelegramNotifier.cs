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
using VpnBackend.Models;

namespace VpnBackend.Services
{
    public class TelegramNotifier
    {
        private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(60) };

        private readonly ITelegramBotClient? _bot;
        private readonly string _chatId;
        private readonly string _channel;
        private readonly string _subUrl;

        private const int MaxMessageLength = 3800;
        private const int MaxRetryAttempts = 3;
        private const string ConfigMessageFormatVersion = "config-v2";
        private const string MessageStateFile = ".telegram-message-ids.json";

        private sealed class TelegramMessageState
        {
            public string ChatId { get; set; } = "";
            public List<int> MessageIds { get; set; } = new();
            public Dictionary<int, string> UndeletableMessages { get; set; } = new();
            public Dictionary<string, int> ConfigMessageIds { get; set; } = new(StringComparer.Ordinal);
        }

        public TelegramNotifier()
            : this(TelegramConfig.Token, TelegramConfig.ChatId,
                   TelegramConfig.ChannelHandle, TelegramConfig.SubscriptionUrl) { }

        public TelegramNotifier(string? botToken, string? chatId, string channel, string subUrl)
        {
            _chatId  = TelegramConfig.NormalizeChatTarget(chatId)?.Trim() ?? "";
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
                if (!await DeleteMessageIfPresentAsync(resolvedChatId, messageId, messageState, ct))
                    return false;

                messageState.MessageIds.Remove(messageId);
                if (!await SaveMessageStateAsync(messageState))
                    return false;
            }

            var ordered = nodes
                .GroupBy(node => node.GetDeduplicationKey(), StringComparer.Ordinal)
                .Select(group => group.First())
                .OrderByDescending(node => node.IsAlive)
                .ThenBy(node => node.PingMs)
                .ToList();

            foreach (var node in ordered)
            {
                var key = GetMessageStateKey(node, includeHealthStatus);
                if (messageState.ConfigMessageIds.ContainsKey(key))
                    continue;

                if (!await SendConfigAsync(node, key, resolvedChatId, messageState, ct, includeHealthStatus))
                    return false;
            }

            var currentKeys = ordered
                .Select(node => GetMessageStateKey(node, includeHealthStatus))
                .ToHashSet(StringComparer.Ordinal);
            foreach (var (key, messageId) in messageState.ConfigMessageIds.ToList())
            {
                if (currentKeys.Contains(key))
                    continue;

                if (!await DeleteMessageIfPresentAsync(resolvedChatId, messageId, messageState, ct))
                    return false;

                messageState.ConfigMessageIds.Remove(key);
                if (!await SaveMessageStateAsync(messageState))
                    return false;
            }

            if (ordered.Count == 0)
            {
                Console.WriteLine("[Telegram] ✓ پیام‌های سرورهای قبلی حذف شدند؛ سرور سالمی برای انتشار وجود ندارد.");
                return true;
            }

            var summary = BuildPost(ordered);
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

        private string BuildPost(List<VpnNode> nodes)
        {
            var localTime = DateTime.UtcNow.AddMinutes(210);
            var protocols = nodes
                .GroupBy(node => node.Protocol)
                .OrderByDescending(group => group.Count())
                .Select(group => $"{group.Key} ({group.Count()})");

            var bestPing = nodes.Min(node => node.PingMs);
            return
                $"⚡️ <b>کانفیگ‌های تست‌شده و سالم</b>\n" +
                $"🕒 {localTime:yyyy/MM/dd HH:mm} (تهران)\n\n" +
                $"✅ سرور سالم: <b>{nodes.Count}</b>\n" +
                $"🚀 بهترین پینگ: <b>{bestPing}ms</b>\n" +
                $"🔐 {EscapeHtml(string.Join(" · ", protocols))}\n\n" +
                $"🔗 <b>سابسکریپشن (خودکار آپدیت):</b>\n" +
                $"<pre>{EscapeHtml(_subUrl)}</pre>\n" +
                $"📢 {EscapeHtml(_channel)}";
        }

        private InlineKeyboardMarkup BuildButtons()
        {
            var handle = _channel.TrimStart('@');
            var text = Uri.EscapeDataString("کانفیگ‌های VPN سالم ۲۴/۷ 👇");

            return new InlineKeyboardMarkup(new[]
            {
                new[] { InlineKeyboardButton.WithUrl("📢 عضویت", $"https://t.me/{handle}") },
                new[]
                {
                    InlineKeyboardButton.WithUrl("🤖 ربات", TelegramConfig.BotLink),
                    InlineKeyboardButton.WithUrl("↗️ اشتراک", $"https://t.me/share/url?url=https://t.me/{handle}&text={text}")
                }
            });
        }

        private static string GetMessageStateKey(VpnNode node, bool includeHealthStatus) =>
            includeHealthStatus
                ? $"{ConfigMessageFormatVersion}|{node.GetDeduplicationKey()}|{(node.IsAlive ? "healthy" : "unhealthy")}"
                : $"{ConfigMessageFormatVersion}|{node.GetDeduplicationKey()}";

        private async Task<bool> SendConfigAsync(
            VpnNode node,
            string key,
            string resolvedChatId,
            TelegramMessageState messageState,
            CancellationToken ct,
            bool includeHealthStatus)
        {
            var label = EscapeHtml(node.BuildTelegramLabel(_channel));
            var link = EscapeHtml(node.OriginalLink);
            var status = includeHealthStatus ? $" · {(node.IsAlive ? "✅ سالم" : "❌ ناموفق")}" : "";
            var text = $"<b>{label}{status}</b>\n<code>{link}</code>";
            if (text.Length > MaxMessageLength)
            {
                Console.WriteLine($"[Telegram] ✗ طول پیام کانفیگ از حد مجاز بیشتر است؛ ارسال نشد: {node.Protocol} {node.Address}:{node.Port}");
                return false;
            }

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

                    messageState.ConfigMessageIds[key] = message.MessageId;
                    if (!await SaveMessageStateAsync(messageState))
                    {
                        try { await GetBot().DeleteMessage(resolvedChatId, message.MessageId, ct); }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (ApiRequestException ex)
                        {
                            Console.WriteLine($"[Telegram] Cleanup deletion failed (API {ex.ErrorCode}).");
                        }

                        messageState.ConfigMessageIds.Remove(key);
                        Console.WriteLine("[Telegram] ✗ ذخیرهٔ شناسهٔ کانفیگ ناموفق بود؛ ارسال متوقف شد.");
                        return false;
                    }

                    Console.WriteLine($"[Telegram] ✓ کانفیگ جدید ارسال شد: {node.Protocol} {node.Address}:{node.Port}");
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
                    Console.WriteLine($"[Telegram] ✗ ارسال کانفیگ ناموفق بود (API {ex.ErrorCode}): {node.Protocol} {node.Address}:{node.Port}");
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

        private async Task<bool> DeleteMessageIfPresentAsync(
            string resolvedChatId,
            int messageId,
            TelegramMessageState messageState,
            CancellationToken ct)
        {
            for (var attempt = 1; attempt <= MaxRetryAttempts; attempt++)
            {
                try
                {
                    await GetBot().DeleteMessage(resolvedChatId, messageId, ct);
                    return true;
                }
                catch (ApiRequestException ex) when (
                    ex.ErrorCode == 400 &&
                    ex.Message.Contains("message to delete not found", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                catch (ApiRequestException ex) when (ex.ErrorCode == 400)
                {
                    var error = GetSafeApiError(ex.Message);
                    messageState.UndeletableMessages[messageId] = error;

                    Console.WriteLine(
                        $"[Telegram] Warning: message {messageId} cannot be deleted (API 400: " +
                        $"{error}); retaining its ID and continuing synchronization.");
                    return true;
                }
                catch (ApiRequestException ex) when (ex.ErrorCode == 429)
                {
                    if (attempt == MaxRetryAttempts)
                    {
                        Console.WriteLine($"[Telegram] Delete rate limit persisted for message {messageId}; synchronization stopped.");
                        return false;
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
                    return false;
                }
                catch (Exception ex)
                {
                    Console.WriteLine(
                        $"[Telegram] Message {messageId} deletion failed ({ex.GetType().Name}); synchronization stopped.");
                    return false;
                }
            }

            return false;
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