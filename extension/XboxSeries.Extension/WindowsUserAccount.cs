using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using Playnite.SDK;
using XboxSeries.Core;

namespace XboxSeries.Extension
{
    /// <summary>
    /// Adapter: the Windows user signed in, with the account picture and full name the first profile takes, and the
    /// pictures a profile can wear: the Gamerpics folder's in the extension's data folder, where the user puts their own,
    /// then the popular gamerpics fetched into it.
    /// </summary>
    internal sealed class WindowsUserAccount : IUserAccount
    {
        private const int NameDisplay = 3;
        private const int ErrorMoreData = 234;

        private static readonly ILogger logger = LogManager.GetLogger();

        private static readonly string[] PictureExtensions = { ".png", ".jpg", ".jpeg", ".gif", ".bmp" };

        /// <summary>
        /// The sizes Windows records the account picture in under AccountPicture, biggest first. It writes all of them
        /// when the picture is set, each a resize of the one the user gave, so the biggest is the most there is to have.
        /// </summary>
        private static readonly string[] PictureSizes =
        {
            "Image1080", "Image448", "Image424", "Image240", "Image208", "Image192",
        };

        /// <summary>Windows' own default user pictures, bigger first: user.png is 448 px, user-192.png is 192.</summary>
        private static readonly string[] DefaultPictures = { "user.png", "user-192.png" };

        private readonly string gamerpicsFolder;
        private readonly PopularGamerpics popular;
        private readonly Lazy<string> realName = new Lazy<string>(ReadRealName);

        /// <param name="dataFolder">The extension's own data folder, which holds the Gamerpics folder.</param>
        /// <param name="popular">The popular gamerpics, fetched into their own folder.</param>
        public WindowsUserAccount(string dataFolder, PopularGamerpics popular)
        {
            gamerpicsFolder = Path.Combine(dataFolder, "Gamerpics");
            this.popular = popular;
        }

        public string Name => Environment.UserName;

        /// <summary>
        /// The full name Windows records for the user: a local or Microsoft account's from this PC's own accounts, which
        /// Windows fills in from the Microsoft account; a domain user's from the domain. Empty when there is none or it
        /// can't be read.
        /// </summary>
        public string RealName => realName.Value;

        /// <summary>
        /// The images in the Gamerpics folder, by name, then the popular gamerpics fetched, most liked first, read afresh
        /// each time. The folder is made if it's missing, so the user can find it.
        /// </summary>
        public IReadOnlyList<string> Gamerpics => OwnGamerpics().Concat(PopularPictures()).ToList();

        private IEnumerable<string> OwnGamerpics()
        {
            try
            {
                Directory.CreateDirectory(gamerpicsFolder);
                return Directory.EnumerateFiles(gamerpicsFolder)
                    .Where(f => PictureExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                    .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch (Exception e) when (IsFileError(e))
            {
                logger.Warn(e, "Couldn't read the Gamerpics folder");
                return new string[0];
            }
        }

        private IEnumerable<string> PopularPictures()
        {
            try
            {
                return popular.Pictures;
            }
            catch (Exception e) when (IsFileError(e))
            {
                logger.Warn(e, "Couldn't read the popular gamerpics");
                return new string[0];
            }
        }

        private static bool IsFileError(Exception e) =>
            e is IOException || e is UnauthorizedAccessException || e is SecurityException || e is ArgumentException || e is NotSupportedException;

        /// <summary>
        /// The account picture, as large as Windows kept it: Who's playing today? draws it 380 round and the
        /// Personalisation pane 120, so 192 px, the one size this used to read, was never enough for either.
        /// Windows' own default user picture for a user who never set one, the larger of the two it ships.
        /// </summary>
        public string Picture
        {
            get
            {
                try
                {
                    var sid = WindowsIdentity.GetCurrent().User?.Value;
                    using (var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\AccountPicture\Users\{sid}"))
                    {
                        var picture = Largest(key);
                        if (picture != null)
                        {
                            return picture;
                        }
                    }
                }
                catch (Exception e) when (e is SecurityException || e is UnauthorizedAccessException || e is IOException)
                {
                    logger.Warn(e, "Couldn't read the Windows account picture");
                }

                return DefaultPicture();
            }
        }

        /// <summary>
        /// The biggest picture <paramref name="key"/> names that is on disk; null with no key, none named, or none of
        /// them still there. Windows writes every size when the picture is set, but an upgrade or a roaming profile
        /// can leave some behind, so each is looked for rather than trusted.
        /// </summary>
        private static string Largest(RegistryKey key)
        {
            foreach (var size in PictureSizes)
            {
                if (key?.GetValue(size) is string picture && File.Exists(picture))
                {
                    return picture;
                }
            }

            return null;
        }

        /// <summary>The bigger of Windows' own default user pictures that is there; null if neither is.</summary>
        private static string DefaultPicture()
        {
            var folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                @"Microsoft\User Account Pictures");
            foreach (var name in DefaultPictures)
            {
                var picture = Path.Combine(folder, name);
                if (File.Exists(picture))
                {
                    return picture;
                }
            }

            return null;
        }

        /// <summary>This PC's own full name for the user, else the domain's display name; empty on any failure, never throwing.</summary>
        private static string ReadRealName()
        {
            try
            {
                return LocalFullName() ?? DomainDisplayName() ?? "";
            }
            catch (Exception e)
            {
                logger.Warn(e, "Couldn't read the Windows user's full name");
                return "";
            }
        }

        /// <summary>
        /// USER_INFO_10's full name for the user, from this PC's own accounts, a Microsoft account's among them; null when
        /// it has none, or for a domain user, whom this PC doesn't know.
        /// </summary>
        private static string LocalFullName()
        {
            if (NetUserGetInfo(null, Environment.UserName, 10, out var buffer) != 0 || buffer == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var info = (UserInfo10)Marshal.PtrToStructure(buffer, typeof(UserInfo10));
                return string.IsNullOrWhiteSpace(info.FullName) ? null : info.FullName.Trim();
            }
            finally
            {
                NetApiBufferFree(buffer);
            }
        }

        /// <summary>The domain's display name for a domain user; null for anyone else, or when it can't be had.</summary>
        private static string DomainDisplayName()
        {
            uint size = 256;
            var name = new StringBuilder((int)size);
            if (!GetUserNameEx(NameDisplay, name, ref size))
            {
                if (Marshal.GetLastWin32Error() != ErrorMoreData)
                {
                    return null;
                }

                name = new StringBuilder((int)size);
                if (!GetUserNameEx(NameDisplay, name, ref size))
                {
                    return null;
                }
            }

            var display = name.ToString().Trim();
            return display.Length == 0 ? null : display;
        }

        [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int NetUserGetInfo(string serverName, string userName, int level, out IntPtr buffer);

        [DllImport("netapi32.dll")]
        private static extern int NetApiBufferFree(IntPtr buffer);

        [DllImport("secur32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetUserNameEx(int nameFormat, StringBuilder name, ref uint size);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct UserInfo10
        {
            public string Name;
            public string Comment;
            public string UserComment;
            public string FullName;
        }
    }
}
