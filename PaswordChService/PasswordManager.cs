using System;
using System.DirectoryServices.AccountManagement;

namespace PaswordChService
{
    /// <summary>Смена паролей: локальные пользователи или Active Directory.</summary>
    public class PasswordManager
    {
        private readonly ServiceConfig _cfg;
        public PasswordManager(ServiceConfig cfg) { _cfg = cfg; }

        // Запросы GUI и фоновая проверка используют разные экземпляры PasswordManager.
        // Для одного логина чтение срока и смена должны выполняться последовательно.
        private static readonly object[] Gates = Array.ConvertAll(new byte[64], _ => new object());

        internal enum Outcome { Skipped, Changed, Failed, CheckFailed }

        public bool ChangePassword(string username, string newPassword, out string error)
            => ChangePassword(username, newPassword, false, out error) == Outcome.Changed;

        internal Outcome ChangePassword(string username, string newPassword, bool expiryOnly, out string error)
        {
            var hash = StringComparer.OrdinalIgnoreCase.GetHashCode(ServiceConfig.ShortName(username));
            lock (Gates[hash & (Gates.Length - 1)])
            {
                error = null;
                var checking = expiryOnly;
                try
                {
                    var domain = string.Equals(_cfg.Mode, "AD", StringComparison.OrdinalIgnoreCase);
                    if (expiryOnly && !domain && !string.Equals(_cfg.Mode, "Local", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Неизвестный режим учётных записей.");

                    using (var ctx = domain
                        ? new PrincipalContext(ContextType.Domain, _cfg.Domain, _cfg.AdAdminUser, _cfg.AdAdminPassword)
                        : new PrincipalContext(ContextType.Machine))
                    using (var user = UserPrincipal.FindByIdentity(ctx, IdentityType.SamAccountName, username))
                    {
                        if (user == null)
                        {
                            error = domain ? "Пользователь AD не найден" : "Локальный пользователь не найден";
                            return checking ? Outcome.CheckFailed : Outcome.Failed;
                        }
                        if (expiryOnly)
                        {
                            if (!string.Equals(user.SamAccountName, username, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidOperationException("Имя учётной записи не совпадает с логином в CSV.");
                            if (!(domain ? PasswordExpiry.CheckDomain(user) : PasswordExpiry.CheckLocal(username)))
                                return Outcome.Skipped;
                            checking = false;
                        }
                        user.SetPassword(newPassword);
                        user.Save();
                        return Outcome.Changed;
                    }
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return checking ? Outcome.CheckFailed : Outcome.Failed;
                }
            }
        }
    }
}
