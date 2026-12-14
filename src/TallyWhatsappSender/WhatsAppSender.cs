using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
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

        // The service waits up to 60 s for WhatsApp to confirm each message, so
        // allow for a few numbers plus the PDF upload.
        private const int SendTimeoutMs = 180000;

        /// <summary>
        /// Called from TDL:
        ///   EXEC COM INTERFACE : WhatsAppEngine : contacts : pdfPath : caption : serviceUrl
        ///
        /// The outcome is displayed from here as well as returned. Not every
        /// TallyPrime build puts the COM return value into $$LastResult, and a
        /// missing dialog makes a failed send look like nothing happened at all.
        /// </summary>
        public string Send(string contacts, string pdfPath, string caption, string serviceUrl)
        {
            string result = Run(contacts, pdfPath, caption, serviceUrl);

            try
            {
                MessageBox.Show(
                    result,
                    "WhatsApp",
                    MessageBoxButtons.OK,
                    result.StartsWith("Error", StringComparison.OrdinalIgnoreCase)
                        ? MessageBoxIcon.Warning
                        : MessageBoxIcon.Information);
            }
            catch
            {
                // No interactive desktop: the log and the return value still
                // carry the result.
            }

            return result;
        }

        /// <summary>
        /// Same as Send, but without the dialog. Used by scripts\selftest.ps1 so
        /// the flow can be exercised outside Tally without a box to click.
        /// </summary>
        public string SendSilent(string contacts, string pdfPath, string caption, string serviceUrl)
        {
            return Run(contacts, pdfPath, caption, serviceUrl);
        }

        private string Run(string contacts, string pdfPath, string caption, string serviceUrl)
        {
            try
            {
                return SendCore(contacts, pdfPath, caption, serviceUrl);
            }
            catch (Exception ex)
            {
                return "Error: " + ex.GetType().Name + ": " + ex.Message;
            }
        }

        private string SendCore(string contacts, string pdfPath, string caption, string serviceUrl)
        {
            var log = new StringBuilder();

            try
            {
                LogFile.Line(log, "Send() called");
                LogFile.Line(log, "contacts = " + contacts);
                LogFile.Line(log, "pdf      = " + pdfPath);
                LogFile.Line(log, "caption  = " + caption);
                LogFile.Line(log, "service  = " + serviceUrl);

                if (string.IsNullOrWhiteSpace(pdfPath))
                {
                    LogFile.Line(log, "no PDF path was supplied - aborting");
                    return "Error: no invoice PDF path was supplied.";
                }

                pdfPath = ResolvePdfPath(pdfPath);
                LogFile.Line(log, "resolved pdf = " + pdfPath + " (exists = " + File.Exists(pdfPath) + ")");

                if (!File.Exists(pdfPath))
                {
                    LogFile.Line(log, "PDF not found - aborting");
                    return "Error: the invoice PDF was not found at " + pdfPath +
                           ". The export may have failed.";
                }

                List<string> numbers = NormalizeNumbers(contacts);
                LogFile.Line(log, "numbers  = " + string.Join(", ", numbers.ToArray()));

                if (numbers.Count == 0)
                {
                    LogFile.Line(log, "no usable number - aborting");
                    return "Error: no valid 10-digit mobile number was found for this party. " +
                           "Please enter a 10-digit mobile number in the party ledger.";
                }

                string archivePath = ArchiveCopy(pdfPath);
                LogFile.Line(log, "archived = " + archivePath);

                string result = PostToService(serviceUrl, numbers, Path.GetFullPath(pdfPath), caption);
                LogFile.Line(log, "service said: " + result);
                return result;
            }
            catch (Exception ex)
            {
                LogFile.Line(log, "ERROR " + ex.GetType().Name + ": " + ex.Message);
                return "Error: " + ex.Message;
            }
            finally
            {
                LogFile.Line(log, "done");
                LogFile.Separator();
            }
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

        private static string ArchiveCopy(string pdfPath)
        {
            try
            {
                string dir = Path.GetDirectoryName(pdfPath);
                string archiveDir = Path.Combine(dir, "sent");
                Directory.CreateDirectory(archiveDir);
                string name = "Invoice_" +
                              DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) +
                              ".pdf";
                string target = Path.Combine(archiveDir, name);
                File.Copy(pdfPath, target, true);
                return target;
            }
            catch { return ""; }
        }
    }

    /// <summary>
    /// Written line by line so the file shows how far a run got even if Tally
    /// is closed while a send is in progress.
    /// </summary>
    internal static class LogFile
    {
        public static void Line(StringBuilder log, string message)
        {
            string line = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "  " + message;
            if (log != null) log.AppendLine(line);

            try
            {
                File.AppendAllText(Path.Combine(Location(), "log.txt"), line + Environment.NewLine);
            }
            catch { }
        }

        public static void Separator()
        {
            try
            {
                File.AppendAllText(Path.Combine(Location(), "log.txt"), new string('-', 40) + Environment.NewLine);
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
