using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace TallyWhatsappSender
{
    /// <summary>
    /// COM-visible bridge called from Tally TDL
    /// (see [COM Interface: WhatsAppEngine] in TDL\WhatsAppSender.tdl).
    ///
    /// The WhatsApp side is a small Node service (service\server.js, built on
    /// whatsapp-web.js) that runs on 127.0.0.1 from Windows logon. This class
    /// checks the inputs and posts the job to it. It uses only the .NET
    /// Framework, because it lives inside Tally's process where no assembly
    /// binding redirect can be added.
    /// </summary>
    [ComVisible(true)]
    [Guid("9f8e7d6c-5b4a-4938-8271-6a5b4c3d2e1f")]
    [ProgId("TallyWhatsappSender.WhatsAppSender")]
    [ClassInterface(ClassInterfaceType.AutoDual)]
    public class WhatsAppSender
    {
        private const string DefaultServiceUrl = "http://127.0.0.1:9340";

        // The service sends one job at a time and waits up to 60 s per message,
        // so a job may sit behind several others. A short limit would report a
        // failure for an invoice that still goes out later.
        private const int SendTimeoutMs = 30 * 60 * 1000;

        /// <summary>
        /// Called from TDL:
        ///   EXEC COM INTERFACE : WhatsAppEngine : contacts : pdfPath : caption : serviceUrl
        ///
        /// Returns once the PDF is copied, so Tally is free while WhatsApp sends.
        /// Only a failure opens a dialog: a success box would take the keyboard
        /// from whoever is typing the next voucher. Successes are in log.txt.
        /// </summary>
        public string Send(string contacts, string pdfPath, string caption, string serviceUrl)
        {
            // Must finish before returning: the next export overwrites this PDF.
            List<string> numbers;
            string pdfCopy;
            string error = Prepare(contacts, pdfPath, caption, serviceUrl, out numbers, out pdfCopy);

            var worker = new Thread(() =>
            {
                string result = error ?? Post(serviceUrl, numbers, pdfCopy, caption);
                if (result.StartsWith("Error", StringComparison.OrdinalIgnoreCase))
                    ShowError(result, contacts, caption);
            });
            worker.IsBackground = true;
            worker.Start();

            return error ?? "Queued: sending on WhatsApp in the background";
        }

        /// <summary>
        /// Same as Send, but waits for the result and shows no dialog. Used by scripts\selftest.ps1 so
        /// the flow can be exercised outside Tally without a box to click.
        /// </summary>
        public string SendSilent(string contacts, string pdfPath, string caption, string serviceUrl)
        {
            List<string> numbers;
            string pdfCopy;
            return Prepare(contacts, pdfPath, caption, serviceUrl, out numbers, out pdfCopy)
                   ?? Post(serviceUrl, numbers, pdfCopy, caption);
        }

        private static void ShowError(string error, string contacts, string caption)
        {
            try
            {
                // Tally may have moved on to another voucher, so say which send
                // failed and keep the box above Tally's window.
                MessageBox.Show(
                    error + "\n\nMobile: " + contacts +
                        (string.IsNullOrWhiteSpace(caption) ? "" : "\nMessage: " + caption),
                    "WhatsApp",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button1,
                    MessageBoxOptions.DefaultDesktopOnly);
            }
            catch
            {
                // No interactive desktop: the log still carries the result.
            }
        }

        /// <summary>
        /// Checks the inputs and copies the PDF. Returns null when the job is
        /// ready to post, otherwise an "Error: ..." line.
        /// </summary>
        private static string Prepare(string contacts, string pdfPath, string caption, string serviceUrl,
                                      out List<string> numbers, out string pdfCopy)
        {
            numbers = null;
            pdfCopy = null;

            try
            {
                LogFile.Separator();
                LogFile.Line("Send() called");
                LogFile.Line("contacts = " + contacts);
                LogFile.Line("pdf      = " + pdfPath);
                LogFile.Line("caption  = " + caption);
                LogFile.Line("service  = " + serviceUrl);

                if (string.IsNullOrWhiteSpace(pdfPath))
                {
                    LogFile.Line("no PDF path was supplied - aborting");
                    return "Error: no invoice PDF path was supplied.";
                }

                pdfPath = ResolvePdfPath(pdfPath);
                LogFile.Line("resolved pdf = " + pdfPath + " (exists = " + File.Exists(pdfPath) + ")");

                if (!File.Exists(pdfPath))
                {
                    LogFile.Line("PDF not found - aborting");
                    return "Error: the invoice PDF was not found at " + pdfPath +
                           ". The export may have failed.";
                }

                numbers = NormalizeNumbers(contacts);
                LogFile.Line("numbers  = " + string.Join(", ", numbers.ToArray()));

                if (numbers.Count == 0)
                {
                    LogFile.Line("no usable number - aborting");
                    return "Error: no valid 10-digit mobile number was found for this party. " +
                           "Please enter a 10-digit mobile number in the party ledger.";
                }

                pdfCopy = ArchiveCopy(Path.GetFullPath(pdfPath));
                LogFile.Line("archived = " + pdfCopy);
                return null;
            }
            catch (Exception ex)
            {
                LogFile.Line("ERROR " + ex.GetType().Name + ": " + ex.Message);
                return "Error: " + ex.Message;
            }
        }

        private static string Post(string serviceUrl, List<string> numbers, string pdfCopy, string caption)
        {
            string result;
            try
            {
                result = PostToService(serviceUrl, numbers, pdfCopy, caption);
            }
            catch (Exception ex)
            {
                result = "Error: " + ex.GetType().Name + ": " + ex.Message;
            }
            // Sends can overlap in the log, so name the job this result is for.
            LogFile.Line("result for " + pdfCopy + ": " + result);
            return result;
        }

        // ----- local WhatsApp service ------------------------------------------

        /// <summary>
        /// Hands the job to the Node service (service\server.js) that install.ps1
        /// starts at logon. It answers with one "Success: ..." or "Error: ..."
        /// line, which is returned as-is. No retry: a failed send is reported.
        /// </summary>
        private static string PostToService(string serviceUrl, List<string> numbers, string pdfPath, string caption)
        {
            string baseUrl = string.IsNullOrWhiteSpace(serviceUrl) ? DefaultServiceUrl : serviceUrl.TrimEnd('/');

            var json = new StringBuilder("{\"numbers\":[");
            for (int i = 0; i < numbers.Count; i++)
            {
                if (i > 0) json.Append(',');
                json.Append(JsonString(numbers[i]));
            }
            json.Append("],\"pdf\":").Append(JsonString(pdfPath))
                .Append(",\"caption\":").Append(JsonString(caption ?? "")).Append('}');
            byte[] body = Encoding.UTF8.GetBytes(json.ToString());

            var request = (HttpWebRequest)WebRequest.Create(baseUrl + "/send");
            request.Method = "POST";
            request.ContentType = "application/json; charset=utf-8";
            request.ContentLength = body.Length;
            request.Timeout = SendTimeoutMs;
            request.ReadWriteTimeout = SendTimeoutMs;
            request.Proxy = null;

            try
            {
                using (Stream stream = request.GetRequestStream())
                {
                    stream.Write(body, 0, body.Length);
                }
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    return ReadBody(response);
                }
            }
            catch (WebException ex)
            {
                var response = ex.Response as HttpWebResponse;
                if (response != null)
                {
                    using (response) return ReadBody(response);
                }
                return "Error: the WhatsApp service on this PC is not answering (" + baseUrl + "). " +
                       "Sign out and back in to Windows, or run scripts\\install.ps1 again. (" + ex.Message + ")";
            }
        }

        private static string ReadBody(HttpWebResponse response)
        {
            using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
            {
                string text = reader.ReadToEnd().Trim();
                return text.Length > 0 ? text : "Error: empty reply from the WhatsApp service (HTTP " + (int)response.StatusCode + ").";
            }
        }

        private static string JsonString(string value)
        {
            var sb = new StringBuilder("\"");
            foreach (char c in value)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }

        // ----- phone numbers ---------------------------------------------------

        /// <summary>
        /// Accepts one or more comma separated numbers and returns WhatsApp-ready
        /// numbers. A plain 10-digit Indian mobile number gets the 91 country
        /// code prefixed automatically.
        /// </summary>
        private static List<string> NormalizeNumbers(string raw)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(raw)) return result;

            foreach (string part in raw.Split(new[] { ',', ';', '/', '|', '\n' },
                                              StringSplitOptions.RemoveEmptyEntries))
            {
                string digits = Regex.Replace(part, @"\D", "");
                if (digits.Length == 0) continue;

                string normalized;
                if (digits.Length == 10)
                    normalized = "91" + digits;                     // 10-digit local number
                else if (digits.Length == 11 && digits[0] == '0')
                    normalized = "91" + digits.Substring(1);        // 0 + 10-digit
                else if (digits.Length == 12 && digits.StartsWith("91"))
                    normalized = digits;                            // already 91 + 10-digit
                else if (digits.Length == 13 && digits.StartsWith("091"))
                    normalized = "91" + digits.Substring(3);
                else if (digits.Length > 10)
                    normalized = digits;                            // assume a country code is present
                else
                    continue;                                       // too short to be valid

                if (!result.Contains(normalized)) result.Add(normalized);
            }
            return result;
        }

        // ----- misc ------------------------------------------------------------

        /// <summary>
        /// Tally can hand us either an absolute path or one relative to its own
        /// working directory. If the file is not found as given, resolve it
        /// against this DLL's folder (the installer puts the DLL in the Tally
        /// working directory) and, as a last resort, by file name alone.
        /// </summary>
        private static string ResolvePdfPath(string pdfPath)
        {
            if (string.IsNullOrWhiteSpace(pdfPath)) return pdfPath;
            if (File.Exists(pdfPath)) return pdfPath;

            string[] roots =
            {
                SafeDirectory(() => Path.GetDirectoryName(typeof(WhatsAppSender).Assembly.Location)),
                SafeDirectory(() => AppDomain.CurrentDomain.BaseDirectory)
            };

            string fileName = Path.GetFileName(pdfPath);
            foreach (string root in roots)
            {
                if (string.IsNullOrEmpty(root)) continue;

                if (!Path.IsPathRooted(pdfPath))
                {
                    string combined = Path.Combine(root, pdfPath);
                    if (File.Exists(combined)) return combined;
                }

                string byName = Path.Combine(root, fileName);
                if (File.Exists(byName)) return byName;
            }

            return pdfPath;
        }

        private static string SafeDirectory(Func<string> factory)
        {
            try { return factory(); } catch { return null; }
        }

        /// <summary>
        /// Copies the PDF to its own folder. The file name stays the same
        /// because the customer sees it in WhatsApp. A failed copy stops the
        /// send: the original may hold another party's invoice by then.
        /// </summary>
        private static string ArchiveCopy(string pdfPath)
        {
            string dir = Path.Combine(
                Path.GetDirectoryName(pdfPath),
                "sent",
                DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture));
            Directory.CreateDirectory(dir);
            string target = Path.Combine(dir, Path.GetFileName(pdfPath));
            File.Copy(pdfPath, target, false);
            return target;
        }
    }

    /// <summary>
    /// Written line by line so the file shows how far a run got even if Tally
    /// is closed while a send is in progress.
    /// </summary>
    internal static class LogFile
    {
        private static readonly object Gate = new object();

        public static void Line(string message)
        {
            Append(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + message);
        }

        public static void Separator()
        {
            Append(new string('-', 40));
        }

        private static void Append(string line)
        {
            try
            {
                lock (Gate)
                {
                    File.AppendAllText(Path.Combine(Location(), "log.txt"), line + Environment.NewLine);
                }
            }
            catch { }
        }

        private static string Location()
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "TallyWhatsAppSender");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }
}
