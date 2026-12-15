using System;
using System.ComponentModel;
using System.DirectoryServices;
using System.DirectoryServices.AccountManagement;
using System.Runtime.InteropServices;

namespace PaswordChService
{
    // Все сравнения по UTC. Только будущая, подтверждённая дата допускает смену.
    internal static class PasswordExpiry
    {
        private const uint Disabled = 0x0002;
        private const uint NormalAccount = 0x0200;
        private const uint NeverExpires = 0x10000;
        private const string ExpiryAttribute = "msDS-UserPasswordExpiryTimeComputed";

        internal static bool IsDue(DateTime lastSet, DateTime expires, DateTime now)
        {
            if (lastSet > now || expires <= now || expires - now >= TimeSpan.FromDays(2))
                return false;

            // Если сама политика не длиннее окна, свежий пароль уже попал бы
            // в него. Не меняем такой пароль на каждой проверке.
            return expires - lastSet > TimeSpan.FromDays(2) || now - lastSet >= expires - now;
        }

        internal static bool IsDomainDue(long lastSet, long expires, uint flags, DateTime now)
        {
            if ((flags & (Disabled | NeverExpires | NormalAccount)) != NormalAccount ||
                lastSet <= 0 || expires <= 0 || expires == long.MaxValue)
                return false;
            return IsDue(DateTime.FromFileTimeUtc(lastSet), DateTime.FromFileTimeUtc(expires), now);
        }

        internal static bool CheckDomain(UserPrincipal user)
        {
            // AD применяет результирующую политику конкретного пользователя, включая FGPP.
            using (var search = new DirectorySearcher((DirectoryEntry)user.GetUnderlyingObject(),
                "(objectClass=user)", new[] { ExpiryAttribute, "pwdLastSet", "userAccountControl" }, SearchScope.Base))
            {
                search.ClientTimeout = TimeSpan.FromSeconds(15);
                var row = search.FindOne();
                if (row == null) throw new InvalidOperationException("Объект AD недоступен.");
                var props = row.Properties;
                if (!props.Contains(ExpiryAttribute) || !props.Contains("pwdLastSet") ||
                    !props.Contains("userAccountControl"))
                    throw new InvalidOperationException("AD не вернул атрибуты срока пароля.");
                return IsDomainDue(Convert.ToInt64(props["pwdLastSet"][0]),
                    Convert.ToInt64(props[ExpiryAttribute][0]), Convert.ToUInt32(props["userAccountControl"][0]),
                    DateTime.UtcNow);
            }
        }

        internal static bool IsLocalDue(uint age, uint maxAge, uint flags, uint expired)
        {
            if ((flags & (Disabled | NeverExpires | NormalAccount)) != NormalAccount ||
                expired != 0 || maxAge == uint.MaxValue || age >= maxAge)
                return false;
            var now = DateTime.UtcNow;
            return IsDue(now.AddSeconds(-(double)age), now.AddSeconds(maxAge - age), now);
        }

        internal static bool CheckLocal(string name)
        {
            IntPtr info = IntPtr.Zero, policy = IntPtr.Zero;
            try
            {
                var status = NetUserModalsGet(null, 0, out policy);
                if (status != 0) throw new Win32Exception(status);
                var maxAge = Marshal.PtrToStructure<Modals0>(policy).MaxPasswordAge;
                if (maxAge == 0 || maxAge == uint.MaxValue) return false;
                status = NetUserGetInfo(null, name, 4, out info);
                if (status != 0) throw new Win32Exception(status);
                var user = Marshal.PtrToStructure<User4>(info);
                return IsLocalDue(user.PasswordAge, maxAge, user.Flags, user.PasswordExpired);
            }
            finally
            {
                if (info != IntPtr.Zero) NetApiBufferFree(info);
                if (policy != IntPtr.Zero) NetApiBufferFree(policy);
            }
        }

        // USER_MODALS_INFO_0 и USER_INFO_4 из lmaccess.h. Указатели зависят от разрядности процесса.
        [StructLayout(LayoutKind.Sequential)]
        private struct Modals0
        {
            public uint MinPasswordLength, MaxPasswordAge, MinPasswordAge, ForceLogoff, PasswordHistoryLength;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct User4
        {
            public IntPtr Name, Password;
            public uint PasswordAge, Privilege;
            public IntPtr HomeDirectory, Comment;
            public uint Flags;
            public IntPtr ScriptPath;
            public uint AuthFlags;
            public IntPtr FullName, UserComment, Parameters, Workstations;
            public uint LastLogon, LastLogoff, AccountExpires, MaxStorage, UnitsPerWeek;
            public IntPtr LogonHours;
            public uint BadPasswordCount, Logons;
            public IntPtr LogonServer;
            public uint CountryCode, CodePage;
            public IntPtr Sid;
            public uint PrimaryGroup;
            public IntPtr Profile, HomeDrive;
            public uint PasswordExpired;
        }

        [DllImport("Netapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int NetUserGetInfo(string server, string name, int level, out IntPtr info);

        [DllImport("Netapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int NetUserModalsGet(string server, int level, out IntPtr info);

        [DllImport("Netapi32.dll")]
        private static extern int NetApiBufferFree(IntPtr buffer);
    }
}
