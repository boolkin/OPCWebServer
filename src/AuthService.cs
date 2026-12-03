using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace OPCWebServer
{
    /// <summary>
    /// Пароль редактора и токены доступа к /api/save.
    ///
    /// Раньше пароль ("12345") лежал в index.html открытым текстом и проверялся
    /// в браузере, а /api/save принимал запросы от кого угодно. Теперь:
    ///   - в config.json хранится только PBKDF2-хеш пароля;
    ///   - клиент обменивает пароль на случайный токен (POST /api/auth);
    ///   - /api/save без действующего токена отклоняется;
    ///   - подбор пароля ограничен: 5 ошибок за 5 минут -> блокировка на 5 минут.
    ///
    /// Это защита от «случайного» доступа в локальной сети, а не от
    /// прослушивания трафика: HTTP идёт без TLS.
    /// </summary>
    public sealed class AuthService
    {
        private const int SaltBytes = 16;
        private const int KeyBytes = 32;
        private const int DefaultIterations = 100000;
        private const int MaxIterations = 1000000;
        private const int MaxFailures = 5;

        private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan BlockDuration = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan DefaultTokenLifetime = TimeSpan.FromHours(8);

        private sealed class AttemptInfo
        {
            public int Failures;
            public DateTime WindowStartUtc;
            public DateTime BlockedUntilUtc;
        }

        private readonly object _sync = new object();
        private readonly Dictionary<string, DateTime> _tokens = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        private readonly Dictionary<string, AttemptInfo> _attempts = new Dictionary<string, AttemptInfo>(StringComparer.Ordinal);
        private readonly TimeSpan _tokenLifetime;

        private string _hash = "";

        public AuthService(string passwordHash, int tokenMinutes)
        {
            _tokenLifetime = TimeSpan.FromMinutes(tokenMinutes >= 5 ? tokenMinutes : 480);
            Configure(passwordHash);
        }

        public bool Enabled
        {
            get { lock (_sync) { return !string.IsNullOrEmpty(_hash); } }
        }

        public void Configure(string passwordHash)
        {
            string hash = string.IsNullOrEmpty(passwordHash) ? "" : passwordHash.Trim();

            if (hash.Length > 0)
            {
                int iterations;
                byte[] salt;
                byte[] key;
                if (!TryParse(hash, out iterations, out salt, out key))
                {
                    Log.Warn("Хеш пароля редактора повреждён — защита /api/save отключена. Задайте пароль заново.");
                    hash = "";
                }
            }

            lock (_sync)
            {
                _hash = hash;
                _tokens.Clear();
                _attempts.Clear();
            }
        }

        public bool CheckPassword(string password)
        {
            string hash;
            lock (_sync) { hash = _hash; }

            if (string.IsNullOrEmpty(hash)) return true; // защита отключена
            return Verify(password, hash);
        }

        public string IssueToken()
        {
            byte[] bytes = new byte[32];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(bytes);
            }

            string token = ToHex(bytes);
            DateTime expiry = DateTime.UtcNow.Add(_tokenLifetime);

            lock (_sync)
            {
                PruneTokens();
                _tokens[token] = expiry;
            }
            return token;
        }

        public bool ValidateToken(string token)
        {
            if (string.IsNullOrEmpty(token)) return false;

            lock (_sync)
            {
                DateTime expiry;
                if (!_tokens.TryGetValue(token, out expiry)) return false;

                if (expiry <= DateTime.UtcNow)
                {
                    _tokens.Remove(token);
                    return false;
                }
                return true;
            }
        }

        public bool IsBlocked(string client, out int retryAfterSeconds)
        {
            retryAfterSeconds = 0;
            if (string.IsNullOrEmpty(client)) client = "?";

            lock (_sync)
            {
                AttemptInfo info;
                if (!_attempts.TryGetValue(client, out info)) return false;

                DateTime now = DateTime.UtcNow;
                if (info.BlockedUntilUtc <= now) return false;

                retryAfterSeconds = (int)Math.Ceiling((info.BlockedUntilUtc - now).TotalSeconds);
                if (retryAfterSeconds < 1) retryAfterSeconds = 1;
                return true;
            }
        }

        public void RegisterFailure(string client)
        {
            if (string.IsNullOrEmpty(client)) client = "?";

            lock (_sync)
            {
                AttemptInfo info;
                if (!_attempts.TryGetValue(client, out info))
                {
                    info = new AttemptInfo();
                    info.WindowStartUtc = DateTime.UtcNow;
                    _attempts[client] = info;
                }

                DateTime now = DateTime.UtcNow;
                if ((now - info.WindowStartUtc) > FailureWindow)
                {
                    info.WindowStartUtc = now;
                    info.Failures = 0;
                }

                info.Failures++;
                if (info.Failures >= MaxFailures)
                {
                    info.BlockedUntilUtc = now.Add(BlockDuration);
                    info.Failures = 0;
                    info.WindowStartUtc = now;
                    Log.Warn("Слишком много неверных паролей с " + client + " — вход заблокирован на 5 минут.");
                }

                if (_attempts.Count > 1000) PruneAttempts(now);
            }
        }

        public void RegisterSuccess(string client)
        {
            if (string.IsNullOrEmpty(client)) return;

            lock (_sync)
            {
                _attempts.Remove(client);
            }
        }

        /// <summary>Создаёт строку вида pbkdf2$итерации$соль$хеш.</summary>
        public static string CreateHash(string password)
        {
            byte[] salt = new byte[SaltBytes];
            using (RNGCryptoServiceProvider rng = new RNGCryptoServiceProvider())
            {
                rng.GetBytes(salt);
            }

            byte[] key;
            using (Rfc2898DeriveBytes derive = new Rfc2898DeriveBytes(password ?? "", salt, DefaultIterations))
            {
                key = derive.GetBytes(KeyBytes);
            }

            return "pbkdf2$" + DefaultIterations.ToString(CultureInfo.InvariantCulture) + "$" +
                   Convert.ToBase64String(salt) + "$" + Convert.ToBase64String(key);
        }

        public static bool Verify(string password, string stored)
        {
            int iterations;
            byte[] salt;
            byte[] expected;
            if (!TryParse(stored, out iterations, out salt, out expected)) return false;

            byte[] actual;
            using (Rfc2898DeriveBytes derive = new Rfc2898DeriveBytes(password ?? "", salt, iterations))
            {
                actual = derive.GetBytes(expected.Length);
            }
            return FixedEquals(actual, expected);
        }

        private static bool TryParse(string stored, out int iterations, out byte[] salt, out byte[] key)
        {
            iterations = 0;
            salt = null;
            key = null;

            if (string.IsNullOrEmpty(stored)) return false;

            string[] parts = stored.Split('$');
            if (parts.Length != 4) return false;
            if (!string.Equals(parts[0], "pbkdf2", StringComparison.OrdinalIgnoreCase)) return false;

            int parsed;
            if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed)) return false;
            if (parsed < 1000 || parsed > MaxIterations) return false;

            try
            {
                salt = Convert.FromBase64String(parts[2]);
                key = Convert.FromBase64String(parts[3]);
            }
            catch (FormatException)
            {
                return false;
            }

            if (salt.Length < 8 || key.Length < 16) return false;

            iterations = parsed;
            return true;
        }

        private void PruneTokens()
        {
            if (_tokens.Count < 64) return;

            DateTime now = DateTime.UtcNow;
            List<string> expired = new List<string>();
            foreach (KeyValuePair<string, DateTime> pair in _tokens)
            {
                if (pair.Value <= now) expired.Add(pair.Key);
            }
            for (int i = 0; i < expired.Count; i++) _tokens.Remove(expired[i]);
        }

        private void PruneAttempts(DateTime now)
        {
            List<string> stale = new List<string>();
            foreach (KeyValuePair<string, AttemptInfo> pair in _attempts)
            {
                AttemptInfo info = pair.Value;
                if (info.BlockedUntilUtc > now) continue;
                if ((now - info.WindowStartUtc) > FailureWindow) stale.Add(pair.Key);
            }
            for (int i = 0; i < stale.Count; i++) _attempts.Remove(stale[i]);
        }

        private static bool FixedEquals(byte[] left, byte[] right)
        {
            if (left == null || right == null) return false;
            if (left.Length != right.Length) return false;

            int difference = 0;
            for (int i = 0; i < left.Length; i++) difference |= left[i] ^ right[i];
            return difference == 0;
        }

        private static string ToHex(byte[] bytes)
        {
            StringBuilder builder = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++) builder.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
            return builder.ToString();
        }
    }
}
