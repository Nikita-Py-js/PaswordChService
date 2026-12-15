using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PaswordChService
{
    /// <summary>Результат смены пароля по одному пользователю.</summary>
    public class PasswordChangeResult
    {
        public string Username { get; set; }
        public string Email { get; set; }
        public string NewPassword { get; set; }
        public bool Success { get; set; }
        public bool? SmtpAccepted { get; set; }
        public string Error { get; set; }
    }

    /// <summary>Обработчик цикла: перебор пользователей и смена паролей.</summary>
    public class EventProcessor
    {
        private readonly ServiceConfig _cfg;
        private readonly PasswordManager _pwdMgr;
        private readonly EmailSender _mailer;
        private readonly string _csvPath;

        public EventProcessor(ServiceConfig cfg)
        {
            _cfg = cfg;
            _pwdMgr = new PasswordManager(cfg);
            _mailer = new EmailSender(cfg);
            _csvPath = cfg.CsvPath;
        }

        // ================================================================
        //  Основной цикл
        // ================================================================

        /// <summary>
        /// Прогон одного цикла смены паролей.
        /// onlyUsernames = null → все из emails.csv (кроме защищённых).
        /// Иначе — только перечисленные.
        /// </summary>
        public List<PasswordChangeResult> RunOnce(IEnumerable<string> onlyUsernames = null)
            => RunCycle(onlyUsernames, false, null);

        internal void RunExpiryCheck(WaitHandle stop)
        {
            if (_cfg.AutoChangeBeforeExpiry) RunCycle(null, true, stop);
        }

        private List<PasswordChangeResult> RunCycle(IEnumerable<string> onlyUsernames, bool expiryOnly, WaitHandle stop)
        {
            var results = new List<PasswordChangeResult>();
            var sync = new object();

            int skipped = 0, checkFailures = 0;
            var mode = expiryOnly ? "проверка срока действия паролей" :
                onlyUsernames == null ? "все пользователи" : "выборочно";
            Logger.Info($"=== Начало цикла обработки ({mode}) ===");

            // --- Читаем CSV в словарь username → email ---
            var csvUsers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (File.Exists(_csvPath))
            {
                foreach (var raw in File.ReadAllLines(_csvPath, Encoding.UTF8))
                {
                    var line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;

                    var parts = line.Split(new[] { ';', ',' }, StringSplitOptions.None);
                    if (parts.Length < 2) { Logger.Warn("Пропущена строка: " + raw); continue; }

                    var email = parts[0].Trim();
                    var user = parts[1].Trim();
                    if (user.Length > 0) csvUsers[user] = email;
                }
            }
            else
            {
                Logger.Warn("Файл emails.csv не найден: " + _csvPath);
            }

            // --- Формируем список целей ---
            var targets = new List<Tuple<string, string>>(); // email, username

            if (onlyUsernames == null)
            {
                foreach (var kv in csvUsers)
                {
                    if (_cfg.IsProtectedUser(kv.Key))
                    {
                        if (!expiryOnly) Logger.Warn($"Пропущен защищённый логин (автоцикл): {kv.Key}");
                        continue;
                    }
                    targets.Add(Tuple.Create(kv.Value, kv.Key));
                }
            }
            else
            {
                foreach (var u in onlyUsernames)
                {
                    if (string.IsNullOrWhiteSpace(u)) continue;
                    var user = u.Trim();

                    if (_cfg.IsProtectedUser(user))
                    {
                        lock (sync)
                            results.Add(new PasswordChangeResult
                            {
                                Username = user,
                                Email = "",
                                Success = false,
                                Error = "Защищённый логин — смена пароля запрещена"
                            });
                        Logger.Warn($"Отказ (защищённый логин): {user}");
                        continue;
                    }

                    if (csvUsers.TryGetValue(user, out var email))
                        targets.Add(Tuple.Create(email, user));
                    else
                    {
                        Logger.Warn("Пользователь '" + user + "' не найден в emails.csv — обрабатываю без email.");
                        targets.Add(Tuple.Create("", user));
                    }
                }
            }

            if (targets.Count == 0)
            {
                Logger.Warn("Список пользователей пуст — нечего обрабатывать.");
                return results;
            }

            // Ограничиваем весь конвейер, включая HTTP, SMTP и паузу между письмами.
            // Не оставляем фоновые задачи после формирования архива и освобождения блокировки.
            using (var client = CreateApiClient())
            using (var journal = _cfg.LogPasswordLinks ? new Logger.LinkJournal() : null)
            {
                Parallel.ForEach(targets, new ParallelOptions { MaxDegreeOfParallelism = 3 }, t =>
                {
                    if (expiryOnly && stop.WaitOne(0)) return;
                    var email = t.Item1;
                    var username = t.Item2;
                    var res = new PasswordChangeResult { Username = username, Email = email };
                    try
                    {
                        var newPassword = GeneratePassword(_cfg.PasswordLength);
                        var outcome = _pwdMgr.ChangePassword(username, newPassword, expiryOnly, out var err);
                        if (outcome == PasswordManager.Outcome.Skipped)
                        {
                            Interlocked.Increment(ref skipped);
                            return;
                        }
                        if (outcome == PasswordManager.Outcome.CheckFailed)
                        {
                            Interlocked.Increment(ref checkFailures);
                            Logger.Warn($"Не удалось проверить срок пароля для '{username}': {err}. Смена пропущена.");
                            return;
                        }
                        if (outcome == PasswordManager.Outcome.Changed)
                        {
                            res.NewPassword = newPassword;
                            res.Success = true;
                            Logger.Info($"Пароль изменён: {username}" + (expiryOnly ? " (до истечения менее 48 ч)" : ""));

                            if (_cfg.SendEmailsToUsers && string.IsNullOrWhiteSpace(email))
                            {
                                res.SmtpAccepted = false;
                                Logger.Warn($"Письмо для '{username}' не отправлено: нет адреса.");
                            }
                            else if (_cfg.SendEmailsToUsers)
                            {
                                res.SmtpAccepted = false;
                                try
                                {
                                    if (_cfg.OtpUseApi)
                                        res.SmtpAccepted = SendPasswordViaApi(client, journal, email, username, newPassword);
                                    else
                                    {
                                        _mailer.SendUserPassword(email, username, newPassword);
                                        res.SmtpAccepted = true;
                                    }
                                    if (res.SmtpAccepted == true)
                                        Logger.Info($"SMTP принял письмо для '{username}'.");
                                }
                                catch (Exception ex)
                                {
                                    Logger.Error($"Приём письма для '{username}' не подтверждён: {ex.GetType().Name}.");
                                }
                                finally { Thread.Sleep(1500); }
                            }
                        }
                        else
                        {
                            res.Success = false;
                            res.Error = err;
                            Logger.Warn($"Не удалось сменить пароль для {username}: {err}");
                        }
                    }
                    catch (Exception ex)
                    {
                        res.Success = false;
                        res.Error = ex.Message;
                        Logger.Error("Ошибка обработки " + username, ex);
                    }

                    lock (sync) results.Add(res);
                });
            }

            var successes = results.Where(r => r.Success).ToList();
            var errors = results.Where(r => !r.Success).ToList();

            // --- Сохраняем новые пароли и создаём ZIP ---
            if (successes.Count > 0)
            {
                Directory.CreateDirectory(_cfg.ArchivePath);
                var resultFile = Path.Combine(_cfg.ArchivePath,
                    "newpasswords_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv");

                File.WriteAllLines(resultFile,
                    successes.Select(r => $"{r.Username};{r.Email};{r.NewPassword}"),
                    Encoding.UTF8);
                Logger.Info("Новые пароли сохранены: " + resultFile);

                try
                {
                    var zip = ZipArchiver.CreateEncryptedZip(resultFile, _cfg.ArchivePath, _cfg.ZipPassword);
                    Logger.Info("Шифрованный ZIP создан: " + zip);
                }
                catch (Exception ex) { Logger.Error("Ошибка архивации", ex); }

                // В режиме полного цикла отправляем отчёт админам.
                if (onlyUsernames == null && !expiryOnly)
                {
                    try
                    {
                        var nextRun = DateTime.Now.AddDays(_cfg.IntervalDays);
                        _mailer.SendAdminReport(successes, errors, nextRun);
                    }
                    catch (Exception ex) { Logger.Error("Ошибка отправки HTML-отчёта админам", ex); }
                }
            }

            // --- Сохраняем ошибки ---
            if (errors.Count > 0)
            {
                Directory.CreateDirectory(_cfg.ErrorUsersPath);
                var errFile = Path.Combine(_cfg.ErrorUsersPath,
                    "errors_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".csv");
                File.WriteAllLines(errFile,
                    errors.Select(r => $"{r.Username};{r.Email};{r.Error}"),
                    Encoding.UTF8);
                Logger.Warn("Ошибки сохранены: " + errFile);
            }

            var expiryInfo = expiryOnly ? $"Без смены: {skipped}, ошибок проверки: {checkFailures}. " : "";
            Logger.Info($"=== Цикл завершён. {expiryInfo}Паролей изменено: {successes.Count}, ошибок смены: {errors.Count}. " +
                        $"Писем принято SMTP: {successes.Count(r => r.SmtpAccepted == true)}, " +
                        $"без подтверждения: {successes.Count(r => r.SmtpAccepted == false)} ===");
            return results.OrderBy(r => r.Username).ToList();
        }

        // ================================================================
        //  Отправка пароля пользователю
        // ================================================================

        private OneTimePasswordClient CreateApiClient()
        {
            if (!_cfg.SendEmailsToUsers || !_cfg.OtpUseApi) return null;
            try
            {
                return new OneTimePasswordClient(_cfg.OtpApiUrl, _cfg.OtpApiKey, _cfg.OtpIgnoreSslErrors);
            }
            catch (Exception ex)
            {
                Logger.Error("Не удалось настроить API, проверьте ApiUrl и ApiKey: " + ex.GetType().Name);
                return null;
            }
        }

        private bool SendPasswordViaApi(OneTimePasswordClient client, Logger.LinkJournal journal,
            string email, string username, string newPassword)
        {
            OneTimePasswordResult result = null;
            Uri link = null;
            if (client != null)
            {
                try
                {
                    result = client.CreateLink(newPassword, _cfg.OtpApiTtlMinutes, _cfg.OtpMaxViews);
                    link = RewritePublicUrl(result.Url, _cfg.OtpPublicBaseUrl);
                }
                catch (OperationCanceledException)
                {
                    Logger.Error($"Для '{username}' API не ответил за {OneTimePasswordClient.TimeoutSeconds} с.");
                }
                catch (Exception ex)
                {
                    // Произвольные сообщения сетевых и JSON-ошибок могут содержать секрет.
                    var reason = ex is OneTimePasswordClient.ApiException ? ex.Message : ex.GetType().Name;
                    Logger.Error($"Ошибка создания ссылки для '{username}': {reason}.");
                }
            }

            if (link == null)
            {
                if (!_cfg.OtpFallbackToPlain)
                {
                    Logger.Warn($"Нет ссылки для '{username}'. FallbackToPlain=false, письмо не отправлено.");
                    return false;
                }
                Logger.Warn($"Нет ссылки для '{username}'. FallbackToPlain=true, отправляю пароль обычным письмом.");
                _mailer.SendUserPassword(email, username, newPassword);
                return true;
            }

            // В общий лог не попадают ни токен, ни произвольные фрагменты URL из ответа.
            var safeUrl = link.GetLeftPart(UriPartial.Authority) + "/…/View.ashx?id=***";
            Logger.Info($"Ссылка для '{username}': {safeUrl}, лимит просмотров: {result.MaxViews}, " +
                        $"срок: {result.ExpiresMinutes} мин.");
            journal?.Append(username, link.AbsoluteUri, result.MaxViews, result.ExpiresMinutes);
            _mailer.SendUserPasswordLink(email, username, link.AbsoluteUri, result.MaxViews, result.ExpiresMinutes);
            return true;
        }

        private static Uri RewritePublicUrl(string url, string publicBase)
        {
            var original = new Uri(url, UriKind.Absolute);
            var link = original;
            if (!string.IsNullOrWhiteSpace(publicBase))
            {
                var root = new Uri(publicBase.TrimEnd('/') + "/", UriKind.Absolute);
                // Для адреса без пути сохраняем виртуальный каталог из ответа IIS.
                var path = root.AbsolutePath == "/" ? original.PathAndQuery :
                    root.AbsolutePath + Path.GetFileName(original.AbsolutePath) + original.Query;
                link = new Uri(root.GetLeftPart(UriPartial.Authority) + path);
            }
            if ((link.Scheme != Uri.UriSchemeHttp && link.Scheme != Uri.UriSchemeHttps) ||
                link.UserInfo.Length != 0)
                throw new UriFormatException();
            return link;
        }

        // ================================================================
        //  Генерация пароля
        // ================================================================

        /// <summary>Криптостойкая генерация пароля с гарантией всех классов символов.</summary>
        private static string GeneratePassword(int length)
        {
            const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ";
            const string lower = "abcdefghijkmnpqrstuvwxyz";
            const string digits = "23456789";
            const string special = "!@#$%^&*";
            const string all = upper + lower + digits + special;

            if (length < 8) length = 8;

            var bytes = new byte[length + 8];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(bytes);

            var sb = new StringBuilder();
            sb.Append(upper[bytes[0] % upper.Length]);
            sb.Append(lower[bytes[1] % lower.Length]);
            sb.Append(digits[bytes[2] % digits.Length]);
            sb.Append(special[bytes[3] % special.Length]);
            for (int i = 4; i < length; i++) sb.Append(all[bytes[i] % all.Length]);

            // Перемешивание Фишера–Йетса
            var chars = sb.ToString().ToCharArray();
            for (int i = chars.Length - 1; i > 0; i--)
            {
                int j = bytes[length + (i % 8)] % (i + 1);
                var t = chars[i]; chars[i] = chars[j]; chars[j] = t;
            }
            return new string(chars);
        }
    }
}
