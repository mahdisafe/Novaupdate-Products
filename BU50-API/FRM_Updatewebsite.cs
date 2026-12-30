using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using BU50_API.BL;
using BU50_API.Properties;
using COMPLib;
using FOCUSAPILib;
using Microsoft.AspNet.SignalR.Client;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using RestSharp;
using System.Diagnostics;
using System.Drawing;
using static System.Windows.Forms.VisualStyles.VisualStyleElement;
using System.Collections.Concurrent;
using System.Globalization;
using System.Configuration;
using System.Runtime.InteropServices;
using System.IO;

namespace BU50_API
{
    public partial class FRM_Updatewebsite : Form
    {
        private static int muincresi = 1;

        private readonly DataTable Dtproducts = new DataTable();
        private readonly string id = Settings.Default.UserId;
        private readonly int number = Settings.Default.pagenumbering;
        private readonly string pass = Settings.Default.Password;
        private readonly string pass2 = Settings.Default.password2;
        private readonly string Servername = Settings.Default.ServerName;
        private readonly string ServerNameExternal = Settings.Default.ServerNameExternal;
        private readonly StringBuilder st = new StringBuilder();


        public SqlConnection con;
        public SqlConnection cons;
        public string DataBase = Settings.Default.DataBase;
        public string db = Settings.Default.DB;
        private bool ischeck;
        private int ist;
        private string MasterId;

        private List<Products> or;
        private string ProductId;
        private string Productname;

        // Accumulator for batch updates
        private readonly List<ProductSyncUpdateDto> _pendingBatch = new List<ProductSyncUpdateDto>();
        private readonly List<string> _batchFailureLog = new List<string>();
        private readonly int _batchSize = ReadIntConfig("BatchSize", 250);
        private readonly int _uiRefreshEvery = Math.Max(5, ReadIntConfig("UiRefreshEvery", 25));
        private readonly double _maxPriceChangePercent = ReadDoubleConfig("MaxPriceChangePercent", 40);
        private readonly bool _autoMode = HasLaunchFlag("--auto") || HasLaunchFlag("--silent");
        private int _processExitCode;

        private static int ReadIntConfig(string key, int defaultValue)
        {
            return int.TryParse(ConfigurationManager.AppSettings[key], out var value) ? value : defaultValue;
        }

        private static double ReadDoubleConfig(string key, double defaultValue)
        {
            return double.TryParse(ConfigurationManager.AppSettings[key], NumberStyles.Any, CultureInfo.InvariantCulture, out var value)
                ? value
                : defaultValue;
        }

        private static bool HasLaunchFlag(string flag)
        {
            return Environment.GetCommandLineArgs()
                .Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));
        }

        private sealed class SyncReportRow
        {
            public string ProductId;
            public string Sku;
            public string MasterId;
            public string Status;
            public string SitePrice;
            public string FocusPrice;
            public string SalePrice;
            public string Stock;
            public string ChangePercent;
            public string Note;
        }

        private sealed class SyncRunStats
        {
            public int Total;
            public int Updated;
            public int SkippedNoSkn;
            public int SkippedExcluded;
            public int SkippedUnlinked;
            public int SkippedUnchanged;
            public int SkippedSuspiciousPrice;
            public int ZeroPrice;
            public readonly List<SyncReportRow> UpdatedRows = new List<SyncReportRow>();
            public readonly List<SyncReportRow> SuspiciousPriceRows = new List<SyncReportRow>();
            public readonly List<SyncReportRow> NoSknRows = new List<SyncReportRow>();
        }

        private string ResolveSyncReportFolder()
        {
            var configured = (ConfigurationManager.AppSettings["SyncReportFolder"] ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(configured))
                return configured;

            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "NovaShop",
                "reports");
        }

        private void ShowError(string message)
        {
            if (_autoMode)
            {
                try
                {
                    var folder = ResolveSyncReportFolder();
                    Directory.CreateDirectory(folder);
                    File.AppendAllText(
                        Path.Combine(folder, $"sync-errors-{DateTime.Now:yyyyMMdd}.log"),
                        $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} | {message}{Environment.NewLine}",
                        Encoding.UTF8);
                }
                catch { }
                Console.WriteLine(message);
                return;
            }

            MessageBox.Show(message);
        }

        private bool IsSuspiciousPriceChange(Products product, double newRegularWithVat, out double sitePrice, out double changePercent)
        {
            sitePrice = 0;
            changePercent = 0;
            if (_maxPriceChangePercent <= 0 || newRegularWithVat <= 0)
                return false;

            if (!double.TryParse(product.regular_price, NumberStyles.Any, CultureInfo.InvariantCulture, out sitePrice) || sitePrice <= 0)
                return false;

            changePercent = Math.Abs(newRegularWithVat - sitePrice) / sitePrice * 100.0;
            return changePercent > _maxPriceChangePercent;
        }

        private static string XmlEsc(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value
                .Replace("&", "&amp;")
                .Replace("<", "&lt;")
                .Replace(">", "&gt;")
                .Replace("\"", "&quot;");
        }

        private static void AppendExcelSheet(StringBuilder sb, string sheetName, string[] headers, IEnumerable<string[]> rows)
        {
            sb.AppendLine($" <Worksheet ss:Name=\"{XmlEsc(sheetName)}\">");
            sb.AppendLine("  <Table>");
            sb.Append("   <Row>");
            foreach (var h in headers)
                sb.Append($"<Cell ss:StyleID=\"Header\"><Data ss:Type=\"String\">{XmlEsc(h)}</Data></Cell>");
            sb.AppendLine("</Row>");

            foreach (var row in rows)
            {
                sb.Append("   <Row>");
                for (var i = 0; i < headers.Length; i++)
                {
                    var cell = i < row.Length ? (row[i] ?? string.Empty) : string.Empty;
                    if (Regex.IsMatch(cell, @"^-?\d+(\.\d+)?$"))
                        sb.Append($"<Cell><Data ss:Type=\"Number\">{XmlEsc(cell)}</Data></Cell>");
                    else
                        sb.Append($"<Cell><Data ss:Type=\"String\">{XmlEsc(cell)}</Data></Cell>");
                }
                sb.AppendLine("</Row>");
            }

            sb.AppendLine("  </Table>");
            sb.AppendLine(" </Worksheet>");
        }

        private string WriteSyncExcelReport(SyncRunStats stats, TimeSpan elapsed, bool debugSingle, string folder, string stamp)
        {
            var path = Path.Combine(folder, $"sync-report-{stamp}.xls");
            var mode = $"{(debugSingle ? "filter" : "full")}{(_autoMode ? " / auto" : string.Empty)}";
            var summaryRows = new[]
            {
                new[] { "وقت التقرير", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") },
                new[] { "الوضع", mode },
                new[] { "المدة", elapsed.ToString(@"mm\:ss") },
                new[] { "حد تغير السعر %", _maxPriceChangePercent.ToString("0.##", CultureInfo.InvariantCulture) },
                new[] { "إجمالي المنتجات", stats.Total.ToString(CultureInfo.InvariantCulture) },
                new[] { "تم إرسالها للموقع", stats.Updated.ToString(CultureInfo.InvariantCulture) },
                new[] { "بدون SKN", stats.SkippedNoSkn.ToString(CultureInfo.InvariantCulture) },
                new[] { "فئة مستثناة", stats.SkippedExcluded.ToString(CultureInfo.InvariantCulture) },
                new[] { "غير مربوط بـ Focus", stats.SkippedUnlinked.ToString(CultureInfo.InvariantCulture) },
                new[] { "بدون تغيير", stats.SkippedUnchanged.ToString(CultureInfo.InvariantCulture) },
                new[] { "سعر مشبوه (لم يُرسل)", stats.SkippedSuspiciousPrice.ToString(CultureInfo.InvariantCulture) },
                new[] { "سعر Focus صفر", stats.ZeroPrice.ToString(CultureInfo.InvariantCulture) },
                new[] { "أخطاء الدفعات", _batchFailureLog.Count.ToString(CultureInfo.InvariantCulture) }
            };

            var updated = stats.UpdatedRows.Select(r => new[]
            {
                r.ProductId, r.Sku, r.MasterId, r.SitePrice, r.FocusPrice, r.SalePrice, r.Stock, r.Status, r.Note
            });
            var suspicious = stats.SuspiciousPriceRows.Select(r => new[]
            {
                r.ProductId, r.Sku, r.MasterId, r.SitePrice, r.FocusPrice, r.ChangePercent, r.Status, r.Note
            });
            var noSkn = stats.NoSknRows.Select(r => new[]
            {
                r.ProductId, r.Sku, r.Status, r.Note
            });
            var failures = _batchFailureLog.Select(line => new[] { line });

            var sb = new StringBuilder();
            sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
            sb.AppendLine("<?mso-application progid=\"Excel.Sheet\"?>");
            sb.AppendLine("<Workbook xmlns=\"urn:schemas-microsoft-com:office:spreadsheet\"");
            sb.AppendLine(" xmlns:ss=\"urn:schemas-microsoft-com:office:spreadsheet\">");
            sb.AppendLine(" <Styles>");
            sb.AppendLine("  <Style ss:ID=\"Header\"><Font ss:Bold=\"1\"/><Interior ss:Color=\"#D9E2F3\" ss:Pattern=\"Solid\"/></Style>");
            sb.AppendLine(" </Styles>");

            AppendExcelSheet(sb, "الملخص", new[] { "البند", "القيمة" }, summaryRows);
            AppendExcelSheet(sb, "تم التحديث",
                new[] { "رقم المنتج", "SKU", "SKN", "سعر الموقع السابق", "سعر Focus", "سعر العرض", "المخزون", "الحالة", "ملاحظة" },
                updated);
            AppendExcelSheet(sb, "أسعار مشبوهة",
                new[] { "رقم المنتج", "SKU", "SKN", "سعر الموقع", "سعر Focus", "نسبة التغير %", "الحالة", "ملاحظة" },
                suspicious);
            AppendExcelSheet(sb, "بدون SKN",
                new[] { "رقم المنتج", "SKU", "الحالة", "ملاحظة" },
                noSkn);
            if (_batchFailureLog.Count > 0)
                AppendExcelSheet(sb, "أخطاء الدفعات", new[] { "التفاصيل" }, failures);

            sb.AppendLine("</Workbook>");
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            File.Copy(path, Path.Combine(folder, "sync-report-latest.xls"), true);
            return path;
        }

        private string WriteSyncReport(SyncRunStats stats, TimeSpan elapsed, bool debugSingle)
        {
            try
            {
                var folder = ResolveSyncReportFolder();
                Directory.CreateDirectory(folder);
                var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                var path = Path.Combine(folder, $"sync-report-{stamp}.txt");
                var lines = new List<string>
                {
                    $"NovaShop product sync report - {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                    $"Mode: {(debugSingle ? "filter" : "full")}{(_autoMode ? " / auto" : string.Empty)}",
                    $"Duration: {elapsed:mm\\:ss}",
                    $"MaxPriceChangePercent: {_maxPriceChangePercent}",
                    "------------------------------------------------------------",
                    $"Total products loaded: {stats.Total}",
                    $"Sent to site: {stats.Updated}",
                    $"Skipped (no SKN): {stats.SkippedNoSkn}",
                    $"Skipped (excluded category): {stats.SkippedExcluded}",
                    $"Skipped (unlinked / not in Focus): {stats.SkippedUnlinked}",
                    $"Skipped (unchanged): {stats.SkippedUnchanged}",
                    $"Skipped (suspicious price change): {stats.SkippedSuspiciousPrice}",
                    $"Zero Focus price: {stats.ZeroPrice}",
                    $"Batch failures: {_batchFailureLog.Count}",
                    "------------------------------------------------------------"
                };

                if (stats.SuspiciousPriceRows.Count > 0)
                {
                    lines.Add("Suspicious price changes (not sent):");
                    lines.AddRange(stats.SuspiciousPriceRows.Select(r =>
                        $"{r.ProductId}|{r.Sku}|{r.MasterId}|site={r.SitePrice}|focus={r.FocusPrice}|change={r.ChangePercent}%"));
                    lines.Add("------------------------------------------------------------");
                }

                if (stats.NoSknRows.Count > 0)
                {
                    lines.Add($"No-SKN samples (first {stats.NoSknRows.Count}):");
                    lines.AddRange(stats.NoSknRows.Select(r => $"{r.ProductId}|{r.Sku}|{r.Status}"));
                }

                File.WriteAllLines(path, lines, Encoding.UTF8);
                File.Copy(path, Path.Combine(folder, "sync-report-latest.txt"), true);

                var excelPath = WriteSyncExcelReport(stats, elapsed, debugSingle, folder, stamp);
                Console.WriteLine("Excel sync report saved: " + excelPath);
                return excelPath;
            }
            catch (Exception ex)
            {
                Console.WriteLine("Failed to write sync report: " + ex.Message);
                return null;
            }
        }

        // Brands that get price-only updates (App.config: PriceOnlyBrands)
        private readonly Regex _priceOnlyBrandRegex = BuildBrandRegex(ConfigurationManager.AppSettings["PriceOnlyBrands"]);

        private static Regex BuildBrandRegex(string csv)
        {
            var brands = (csv ?? string.Empty)
                .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(b => b.Trim())
                .Where(b => b.Length > 0)
                .Select(Regex.Escape)
                .ToList();
            return brands.Count == 0
                ? null
                : new Regex($@"\b({string.Join("|", brands)})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        }

        private bool IsPriceOnlyBrand(string siteName, string focusName)
        {
            if (_priceOnlyBrandRegex == null) return false;
            return _priceOnlyBrandRegex.IsMatch(siteName ?? string.Empty) || _priceOnlyBrandRegex.IsMatch(focusName ?? string.Empty);
        }


        // Stopwatches to track durations
        private readonly Stopwatch _fetchSw = new Stopwatch();
        private readonly Stopwatch _updateSw = new Stopwatch();
        private CancellationTokenSource _skuSearchCts;
        private CancellationTokenSource _fullUpdateCts;
        private bool _autoUpdateStarted;

        /// <summary>
        /// Admin sync currently accepts writes on www.efifty.com.
        /// api.efifty.com can read the list, but POST /bulk-sync returns IIS 403.
        /// </summary>
        private static string ResolveNovaShopApiBaseUrl()
        {
            var baseUrl = (Settings.Default.WebsiteUrl ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(baseUrl))
                baseUrl = "https://www.efifty.com";

            if (!baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                !baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                baseUrl = "https://" + baseUrl;
            }

            baseUrl = baseUrl.TrimEnd('/');

            Uri uri;
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out uri))
                return "https://www.efifty.com";

            var host = uri.Host ?? string.Empty;
            if (host.Equals("efifty.com", StringComparison.OrdinalIgnoreCase) ||
                host.Equals("www.efifty.com", StringComparison.OrdinalIgnoreCase) ||
                host.Equals("api.efifty.com", StringComparison.OrdinalIgnoreCase) ||
                host.Equals("api.www.efifty.com", StringComparison.OrdinalIgnoreCase))
            {
                return "https://www.efifty.com";
            }

            return baseUrl;
        }

        // JWT admin tokens must be sent as Bearer. Legacy nsk_ keys stay on X-Api-Key.
        private static void ApplyNovaShopAuth(HttpClient client)
        {
            var key = (Settings.Default.ApiKey ?? string.Empty).Trim();
            if (key.StartsWith("eyJ", StringComparison.Ordinal))
                client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
            else if (!string.IsNullOrWhiteSpace(key))
                client.DefaultRequestHeaders.Add("X-Api-Key", key);
        }

        public FRM_Updatewebsite()
        {
            InitializeComponent();

            // Migrate saved storefront URL → API host (one-time persist).
            var resolvedApi = ResolveNovaShopApiBaseUrl();
            if (!string.Equals(Settings.Default.WebsiteUrl?.TrimEnd('/'), resolvedApi, StringComparison.OrdinalIgnoreCase))
            {
                Settings.Default.WebsiteUrl = resolvedApi;
                Settings.Default.Save();
            }

            if (Settings.Default.CompCode == "")
            {
                var frm = new FRM_Config();
                frm.ShowDialog();
            }

            con = new SqlConnection(
                $@"Server={Servername};Database={DataBase};Integrated Security=false;User ID={id};Password={pass}");


            cons = new SqlConnection(
                $@"Server={ServerNameExternal};Database={db};Integrated Security=false;User ID={id};Password={pass2}");


            try
            {
                con.Open();
                //JobManager.Initialize();

                //object sender = null;
                //EventArgs e = null;
                //JobManager.AddJob(() => btnupdate_Click(sender, e), s => s.ToRunEvery(300).Seconds()
                //); 

                #region iniFocust

                sCompCode = Settings.Default.CompCode;
                seqId = 0;

                cd = new CompanyDetails();
                fm = new FMaster();
                cmp = new Init();
                ft = new Transaction();
                fr = new FReport();
                frs = new FRateMaster();

                cmp.InitComp(sCompCode);
                cd.Open(0);
                var companyName = cd.CompanyName;

                #endregion
            }
            catch (Exception)
            {
                MessageBox.Show(@"تأكد من الاتصال للسيرفر", "", MessageBoxButtons.OK, MessageBoxIcon.Stop);
                Application.ExitThread();
            }
        }

 
        //Add a prepared update object to the batch (deduped by Woo product id within pending batch)
        // When trackStock is false: prices only — preserve existing stock fields (do not zero them).
        // Status: no price -> draft; forcePublish -> published; otherwise keep the site's current status
        // (products drafted manually on the site stay hidden).
        private void AddUpdateToBatch(string productIdStr, double wqty, double saleingprice, decimal schemeRateWithVat, string skn, bool trackStock, int? currentStockQty = null, string currentStatus = null, bool forcePublish = false, string keepBarcode = null)
        {
            if (!int.TryParse(productIdStr, out var productId))
            {
                UpdateProduct(productIdStr, wqty, saleingprice / 1.15, skn, trackStock, schemeRateWithVat);
                return;
            }

            var updateObj = new ProductSyncUpdateDto
            {
                ProductId = productId,
                // Keep a GTIN already stored on the site; otherwise continue writing the Focus SKN.
                Barcode = IsGtin(keepBarcode) ? keepBarcode.Trim() : (skn ?? string.Empty),
                Price = saleingprice > 0 ? (decimal)saleingprice : 0m,
                DiscountPrice = schemeRateWithVat > 0 ? (decimal?)schemeRateWithVat : null,
                // manage_stock off → keep current qty; never push 0 and wipe site stock
                StockQuantity = trackStock
                    ? Convert.ToInt32(Math.Round(wqty))
                    : (currentStockQty ?? 0),
                ManageStock = trackStock,
                Status = saleingprice <= 0 ? "draft"
                    : forcePublish || string.IsNullOrWhiteSpace(currentStatus) ? "published"
                    : currentStatus
            };

            var existingIdx = _pendingBatch.FindIndex(d => d.ProductId == productId);
            if (existingIdx >= 0)
                _pendingBatch[existingIdx] = updateObj;
            else
                _pendingBatch.Add(updateObj);
        }


        // WooCommerce API helpers removed as they are no longer needed for direct DB synchronization.

        //Send current batch to NovaShopDB
        //Send current batch to NovaShop via API
        private async Task SendBatchUpdatesAsync()
        {
            if (_pendingBatch.Count == 0) return;

            var batchCopy = new List<ProductSyncUpdateDto>(_pendingBatch);
            _pendingBatch.Clear();

            try
            {
                var baseUrl = ResolveNovaShopApiBaseUrl();

                using (var client = new HttpClient())
                {
                    client.Timeout = TimeSpan.FromMinutes(5);
                    ApplyNovaShopAuth(client);

                    var jsonPayload = JsonConvert.SerializeObject(batchCopy);
                    var content = new StringContent(jsonPayload, Encoding.UTF8, "application/json");

                    var response = await client.PostAsync($"{baseUrl}/api/admin/products/bulk-sync", content);
                    response.EnsureSuccessStatusCode();
                }

                Console.WriteLine($"Successfully updated {batchCopy.Count} products in NovaShop via API.");
            }
            catch (Exception ex)
            {
                _batchFailureLog.Add($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} | batch API update error | count={batchCopy.Count} | {ex.Message}");
                Console.WriteLine($"Batch update API error: {ex.Message}");
            }
        }

        private async Task<List<Products>> FetchAllProductsAsync(CancellationToken cancellationToken = default)
        {
            _fetchSw.Restart();
            var filteredProducts = new List<Products>();

            try
            {
                lblStatus.Text = @"جاري تحميل المنتجات من الموقع...";
                lblTotalProducts.Text = @"0";
                progressBar1.Visible = true;
                progressBar1.Style = ProgressBarStyle.Marquee;

                var skuFilter = (txtsku?.Text ?? string.Empty).Trim();
                var baseUrl = ResolveNovaShopApiBaseUrl();

                using (var client = new HttpClient())
                {
                    client.Timeout = TimeSpan.FromMinutes(5);
                    ApplyNovaShopAuth(client);

                    var response = await client.GetAsync($"{baseUrl}/api/admin/products/sync-list", cancellationToken);
                    response.EnsureSuccessStatusCode();

                    var json = await response.Content.ReadAsStringAsync();
                    var jObj = JObject.Parse(json);
                    var syncList = jObj["data"]?.ToObject<List<ProductSyncDto>>();

                    if (syncList != null)
                    {
                        foreach (var item in syncList)
                        {
                            var categoriesList = new List<BU50_API.BL.Category>();
                            if (item.CategoryIds != null)
                            {
                                foreach (var catId in item.CategoryIds)
                                {
                                    categoriesList.Add(new BU50_API.BL.Category
                                    {
                                        Id = catId,
                                        Name = "Category",
                                        Slug = "category"
                                    });
                                }
                            }

                            var p = new Products
                            {
                                id = item.ProductId.ToString(),
                                Name = item.Name ?? string.Empty,
                                sku = item.SKU ?? string.Empty,
                                barcode = item.Barcode ?? string.Empty,
                                _custom_skn = item.Barcode ?? string.Empty,
                                price = item.Price.ToString(CultureInfo.InvariantCulture),
                                regular_price = item.Price.ToString(CultureInfo.InvariantCulture),
                                sale_price = item.DiscountPrice?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                                stock_quantity = item.StockQuantity,
                                manage_stock = item.ManageStock,
                                status = item.Status ?? string.Empty,
                                on_sale = item.DiscountPrice.HasValue && item.DiscountPrice.Value > 0,
                                Categories = categoriesList.ToArray()
                            };

                            if (!string.IsNullOrWhiteSpace(skuFilter))
                            {
                                if (!p.sku.Contains(skuFilter, StringComparison.OrdinalIgnoreCase) &&
                                    !p._custom_skn.Contains(skuFilter, StringComparison.OrdinalIgnoreCase) &&
                                    !p.Name.Contains(skuFilter, StringComparison.OrdinalIgnoreCase))
                                {
                                    continue;
                                }
                            }

                            filteredProducts.Add(p);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"خطأ أثناء تحميل المنتجات: {ex.Message}");
                if (_autoMode)
                    throw;
                MessageBox.Show($"خطأ أثناء تحميل المنتجات: {ex.Message}");
            }
            finally
            {
                _fetchSw.Stop();
                lblStatus.Text = $"تم تحميل {filteredProducts.Count} منتج في {_fetchSw.Elapsed:mm\\:ss}.";
                progressBar1.Visible = false;
                progressBar1.Style = ProgressBarStyle.Continuous;
            }

            lblProducts.Text = filteredProducts.Count.ToString();
            return filteredProducts;
        }


        private async Task LoadProductsIntoDataGridViewAsync(CancellationToken cancellationToken = default)
        {
            var products = await FetchAllProductsAsync(cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();

            // Bind products to DataGridView
            grdproduct.AutoGenerateColumns = false; // we will define columns explicitly
            grdproduct.Columns.Clear();

            // Define columns explicitly for better control/order
            grdproduct.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = "المعرف",
                DataPropertyName = "id",
                Name = "colId",
                AutoSizeMode = DataGridViewAutoSizeColumnMode.AllCells
            });
            grdproduct.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = "الاسم",
                DataPropertyName = "Name",
                Name = "colName",
                AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill
            });
            grdproduct.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = "SKU",
                DataPropertyName = "sku",
                Name = "colSku",
                AutoSizeMode = DataGridViewAutoSizeColumnMode.AllCells
            });
            grdproduct.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = "التصنيف",
                DataPropertyName = "CategoriesText",
                Name = "colCategories",
                AutoSizeMode = DataGridViewAutoSizeColumnMode.AllCells
            });
            grdproduct.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = "السعر (Price)",
                DataPropertyName = "price",
                Name = "colPrice",
                AutoSizeMode = DataGridViewAutoSizeColumnMode.AllCells
            });
            grdproduct.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = "سعر البيع (Regular)",
                DataPropertyName = "regular_price",
                Name = "colRegular",
                AutoSizeMode = DataGridViewAutoSizeColumnMode.AllCells
            });
            grdproduct.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = "سعر العرض (Sale)",
                DataPropertyName = "sale_price",
                Name = "colSale",
                AutoSizeMode = DataGridViewAutoSizeColumnMode.AllCells
            });
            grdproduct.Columns.Add(new DataGridViewTextBoxColumn
            {
                HeaderText = "المخزون",
                DataPropertyName = "stock_quantity",
                Name = "colStock",
                AutoSizeMode = DataGridViewAutoSizeColumnMode.AllCells
            });

            grdproduct.DataSource = products;
            lblTotalProducts.Text = products.Count.ToString();
            lblProducts.Text = products.Count.ToString();
            lblStatus.Text = $"تم تحميل {products.Count} منتج — يبدأ التحديث...";

            // Start the update process only after all products are loaded
            if (products.Count > 0)
            {
                var debugSingle = !string.IsNullOrWhiteSpace((txtsku?.Text ?? string.Empty).Trim());
                await UpdateUIAfterProductsLoaded(products, debugSingle, cancellationToken);
            }
        }

        // Lightweight Focus product info for prefetch
        private sealed class FocusProductInfo
        {
            public int MasterId { get; set; }
            public string Name { get; set; }
            public string BarcodeYH { get; set; }
            public double SellPrice { get; set; }
        }

        // Row of TrakingOrdersDB.ProductSyncMapping: fixed site product -> Focus item link with per-product rules.
        // MasterId NULL = never sync. SyncStock NULL = follow site manage_stock, 0 = price only, 1 = always sync stock.
        private sealed class SyncMapping
        {
            public int? MasterId { get; set; }
            public bool SyncPrice { get; set; }
            public bool? SyncStock { get; set; }
        }

        private static Dictionary<int, SyncMapping> LoadSyncMappings(SqlConnection externalConnection)
        {
            var result = new Dictionary<int, SyncMapping>();
            try
            {
                using (var cmd = new SqlCommand("SELECT ProductId, MasterId, SyncPrice, SyncStock FROM ProductSyncMapping", externalConnection))
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        result[reader.GetInt32(0)] = new SyncMapping
                        {
                            MasterId = reader.IsDBNull(1) ? (int?)null : reader.GetInt32(1),
                            SyncPrice = reader.GetBoolean(2),
                            SyncStock = reader.IsDBNull(3) ? (bool?)null : reader.GetBoolean(3)
                        };
                    }
                }
            }
            catch (SqlException ex)
            {
                Console.WriteLine("ProductSyncMapping not loaded: " + ex.Message);
            }
            return result;
        }

        // GTIN/EAN/UPC: 8, 12, 13 or 14 digits with a valid check digit. Used so a filled GTIN is not treated as SKN.
        private static bool IsGtin(string value)
        {
            var s = (value ?? string.Empty).Trim();
            if (s.Length != 8 && s.Length != 12 && s.Length != 13 && s.Length != 14) return false;
            for (var i = 0; i < s.Length; i++)
                if (s[i] < '0' || s[i] > '9') return false;

            var sum = 0;
            var multiplyByThree = true;
            for (var i = s.Length - 2; i >= 0; i--)
            {
                var d = s[i] - '0';
                sum += multiplyByThree ? d * 3 : d;
                multiplyByThree = !multiplyByThree;
            }
            var check = (10 - (sum % 10)) % 10;
            return check == (s[s.Length - 1] - '0');
        }

        private static readonly Regex FanSuffixRegex = new Regex(@"\s*FAN$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // Split ACs exist in Focus as "<model> FAN" (priced) + "<model> COM" (price 0); key both the site SKU and
        // the FAN barcode by the bare model so they match.
        private static string BarcodeKey(string barcode)
        {
            var b = (barcode ?? string.Empty).Trim();
            return FanSuffixRegex.Replace(b, string.Empty).Trim();
        }

        // Latest Focus sell price (srate c=1, pty=0, Vals0) — avoids per-item FRateMaster COM
        private Dictionary<int, double> LoadFocusSellPriceMap(SqlConnection sql, IEnumerable<int> masterIds)
        {
            var result = new Dictionary<int, double>();
            var ids = masterIds?.Distinct().ToList() ?? new List<int>();
            if (ids.Count == 0 || sql == null) return result;

            const int chunk = 400;
            for (int i = 0; i < ids.Count; i += chunk)
            {
                var slice = ids.Skip(i).Take(chunk).ToList();
                var inList = string.Join(",", slice);
                var query = $@"
SELECT s.prod, s.Vals0
FROM srate s
INNER JOIN (
    SELECT prod, MAX(Date_) AS MaxDate
    FROM srate
    WHERE c = 1 AND pty = 0 AND prod IN ({inList})
    GROUP BY prod
) t ON s.prod = t.prod AND s.Date_ = t.MaxDate
WHERE s.c = 1 AND s.pty = 0";

                using (var cmd = new SqlCommand(query, sql))
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                    {
                        if (reader.IsDBNull(1)) continue;
                        var prod = Convert.ToInt32(reader.GetValue(0));
                        var rate = Convert.ToDouble(reader.GetValue(1));
                        if (rate > 0) result[prod] = rate;
                    }
                }
            }
            return result;
        }

        // Active Focus schemes ending with ON — one SQL round-trip instead of per product
        private Dictionary<int, Tuple<decimal, string>> LoadFocusSchemeMap(SqlConnection sql, IEnumerable<int> masterIds)
        {
            var result = new Dictionary<int, Tuple<decimal, string>>();
            var ids = masterIds?.Distinct().ToList() ?? new List<int>();
            if (ids.Count == 0 || sql == null) return result;

            var currentDate = GetFocusDate(DateTime.Now);
            const int chunk = 400;
            for (int i = 0; i < ids.Count; i += chunk)
            {
                var slice = ids.Skip(i).Take(chunk).ToList();
                var inList = string.Join(",", slice);
                var query = $@"
SELECT SchemeBody.Product, SchemeBody.Rate, SchemeHeader.SchemeName, SchemeBody.BodyId
FROM SchemeHeader
INNER JOIN SchemeBody ON SchemeHeader.Id = SchemeBody.Id
WHERE SchemeBody.Product IN ({inList})
  AND @CurrentDate BETWEEN StDate AND EndDate
  AND RTRIM(SchemeHeader.SchemeName) LIKE '% ON'
ORDER BY SchemeBody.BodyId DESC";

                using (var cmd = new SqlCommand(query, sql))
                {
                    cmd.Parameters.AddWithValue("@CurrentDate", currentDate);
                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            var prod = Convert.ToInt32(reader.GetValue(0));
                            if (result.ContainsKey(prod)) continue; // first row = highest BodyId
                            var rate = Convert.ToDecimal(reader.GetValue(1));
                            var name = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                            if (rate > 0 && name.Trim().EndsWith("ON", StringComparison.OrdinalIgnoreCase))
                                result[prod] = Tuple.Create(rate, name);
                        }
                    }
                }
            }
            return result;
        }

        // Prefetch Focus mapping for a list of MasterIds in chunks to reduce per-item SQL calls
        private Dictionary<int, FocusProductInfo> LoadFocusProductInfoMap(SqlConnection sql, IEnumerable<int> masterIds)
        {
            var result = new Dictionary<int, FocusProductInfo>();
            var ids = masterIds?.Distinct().ToList() ?? new List<int>();
            if (ids.Count == 0) return result;

            const int chunk = 500; // SQL parameter limit safe chunk
            for (int i = 0; i < ids.Count; i += chunk)
            {
                var slice = ids.Skip(i).Take(chunk).ToList();
                var sb = new StringBuilder();
                // Qualify columns and filter by mr001.MasterId (u0001 uses ExtraId)
                sb.Append("SELECT mr001.MasterId, mr001.Name, u0001.BarcodeYH FROM u0001 INNER JOIN mr001 ON u0001.ExtraId = mr001.MasterId WHERE mr001.MasterId IN (");
                for (int p = 0; p < slice.Count; p++)
                {
                    if (p > 0) sb.Append(',');
                    sb.Append("@p").Append(p);
                }
                sb.Append(")");

                using (var cmd = new SqlCommand(sb.ToString(), sql))
                {
                    for (int p = 0; p < slice.Count; p++)
                    {
                        cmd.Parameters.AddWithValue("@p" + p, slice[p]);
                    }
                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            var mid = reader.GetInt32(0);
                            result[mid] = new FocusProductInfo
                            {
                                MasterId = mid,
                                Name = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                                BarcodeYH = reader.IsDBNull(2) ? string.Empty : reader.GetString(2)
                            };
                        }
                    }
                }
            }
            return result;
        }

        // Prefetch Focus mapping by BarcodeYH (Woo SKU) for products with empty/non-numeric _custom_skn
        private Dictionary<string, FocusProductInfo> LoadFocusProductInfoByBarcodeMap(SqlConnection sql, IEnumerable<string> skus)
        {
            var result = new Dictionary<string, FocusProductInfo>(StringComparer.OrdinalIgnoreCase);
            var values = (skus ?? Enumerable.Empty<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (values.Count == 0) return result;

            const int chunk = 400; // keep SQL params in safe range
            for (int i = 0; i < values.Count; i += chunk)
            {
                var slice = values.Skip(i).Take(chunk).ToList();
                var sb = new StringBuilder();
                sb.Append("SELECT mr001.MasterId, mr001.Name, u0001.BarcodeYH FROM u0001 INNER JOIN mr001 ON u0001.ExtraId = mr001.MasterId WHERE u0001.BarcodeYH IN (");
                for (int p = 0; p < slice.Count; p++)
                {
                    if (p > 0) sb.Append(',');
                    sb.Append("@b").Append(p);
                }
                sb.Append(")");

                using (var cmd = new SqlCommand(sb.ToString(), sql))
                {
                    for (int p = 0; p < slice.Count; p++)
                    {
                        cmd.Parameters.AddWithValue("@b" + p, slice[p]);
                    }

                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            var barcode = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                            if (string.IsNullOrWhiteSpace(barcode)) continue;
                            barcode = barcode.Trim();
                            result[barcode] = new FocusProductInfo
                            {
                                MasterId = reader.GetInt32(0),
                                Name = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                                BarcodeYH = barcode
                            };
                        }
                    }
                }
            }

            return result;
        }

        // Focus mapping keyed by BarcodeKey (accepts "<sku> FAN" barcodes). When several Focus items share a key
        // (e.g. AC FAN + COM units), the one with a sell price wins. Used for price-only brands.
        private Dictionary<string, FocusProductInfo> LoadFocusProductInfoByModelMap(SqlConnection sql, IEnumerable<string> skus)
        {
            var result = new Dictionary<string, FocusProductInfo>(StringComparer.OrdinalIgnoreCase);
            var values = (skus ?? Enumerable.Empty<string>())
                .Select(BarcodeKey)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .SelectMany(s => new[] { s, s + " FAN", s + "FAN" })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (values.Count == 0) return result;

            const int chunk = 600; // keep SQL params in safe range
            for (int i = 0; i < values.Count; i += chunk)
            {
                var slice = values.Skip(i).Take(chunk).ToList();
                var sb = new StringBuilder();
                sb.Append(@"SELECT mr001.MasterId, mr001.Name, u0001.BarcodeYH, ISNULL(pr.Vals0, 0)
FROM u0001 INNER JOIN mr001 ON u0001.ExtraId = mr001.MasterId
OUTER APPLY (SELECT TOP 1 s.Vals0 FROM srate s WHERE s.prod = mr001.MasterId AND s.c = 1 AND s.pty = 0 ORDER BY s.Date_ DESC) pr
WHERE u0001.BarcodeYH IN (");
                for (int p = 0; p < slice.Count; p++)
                {
                    if (p > 0) sb.Append(',');
                    sb.Append("@b").Append(p);
                }
                sb.Append(")");

                using (var cmd = new SqlCommand(sb.ToString(), sql))
                {
                    for (int p = 0; p < slice.Count; p++)
                    {
                        cmd.Parameters.AddWithValue("@b" + p, slice[p]);
                    }

                    using (var reader = cmd.ExecuteReader())
                    {
                        while (reader.Read())
                        {
                            var barcode = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                            if (string.IsNullOrWhiteSpace(barcode)) continue;
                            barcode = barcode.Trim();
                            var candidate = new FocusProductInfo
                            {
                                MasterId = reader.GetInt32(0),
                                Name = reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                                BarcodeYH = barcode,
                                SellPrice = Convert.ToDouble(reader.GetValue(3))
                            };
                            var key = BarcodeKey(barcode);
                            if (!result.TryGetValue(key, out var existing) || (existing.SellPrice <= 0 && candidate.SellPrice > 0))
                                result[key] = candidate;
                        }
                    }
                }
            }

            return result;
        }

        // Faster stock processor without DataRow dependency
        private List<string> ProcessStockFast(int masterId, string name, string barcodeYH, string productId, ref double pQty, ref double avgVal)
        {
            var storeRules = new List<(int StoreId, string StoreName, int MinBuffer)>
            {
                (354157, "Online Store Hassa", 0),
                (111, "MAIN STORE-OK", 0),
                (5, "Maisam store", 1),
                (24, "HOFUFSTORE-OK", 0),
                (91, "Zahran Shop", 1),
                (354177, "FRDUSE", 1),
                (89, "Techno 60ST", 2),
                (92, "Khaldia Store", 0),
                (20, "Qatef Store", 1),
                (16, "Ali2 Shop", 1),
                (127, "Mjbmega Store", 1),
                (354174, "Ryadh", 0),
                (1114, "H Mega Hasa", 1),
                (14, "Usra-OK", 1),
                (354178, "Khbar Store", 1),
                (7398, "Menezla Store", 2),
                (125, "kulibyah Store", 1),
                (123, "rashdia  wh", 1),
                (123, "faisalya  store", 1),
            };

            double totalPQty = 0;
            var wh = new List<string>();
            foreach (var rule in storeRules)
            {
                double storePQty = 0;
                double storeAvgVal = 0;
                fr.GetStockOn(masterId, DateTime.Now.Date, rule.StoreId, ref storePQty, ref storeAvgVal);
                if (storePQty >= rule.MinBuffer)
                {
                    var usable = Math.Max(0, storePQty - rule.MinBuffer);
                    if (usable > 0)
                    {
                        totalPQty += usable;
                        wh.Add(rule.StoreName);
                    }
                }
            }
            pQty = totalPQty;
            return wh;
        }

        // Compare current site values with new values to skip unchanged updates.
        // When manage_stock is off, only price/sale changes trigger an update (stock is ignored).
        private static bool ShouldIncludeUpdate(Products p, bool trackStock, bool forcePublish, double newQty, double newRegularWithVat, decimal newSaleWithVat)
        {
            try
            {
                // manage_stock must be switched (price-only brands turn it off)
                if (p.manage_stock != trackStock) return true;

                if (forcePublish && newRegularWithVat > 0 && !string.Equals(p.status, "published", StringComparison.OrdinalIgnoreCase))
                    return true;

                if (trackStock)
                {
                    var curQty = p.stock_quantity ?? 0;
                    if (Math.Abs(curQty - newQty) > 0.01) return true;
                }

                // prices are strings; parse if possible
                double curReg = 0; double.TryParse(p.regular_price, NumberStyles.Any, CultureInfo.InvariantCulture, out curReg);
                double curSale = 0; double.TryParse(p.sale_price, NumberStyles.Any, CultureInfo.InvariantCulture, out curSale);
                var ns = (double)newSaleWithVat;
                // allow small formatting differences (0.1 SAR)
                if (Math.Abs(curReg - newRegularWithVat) > 0.1) return true;
                if (Math.Abs(curSale - ns) > 0.1) return true;

                // Site has no sale price but Focus has an active scheme offer
                if (ns > 0 && string.IsNullOrWhiteSpace(p.sale_price)) return true;

                // API reports not on sale while Focus has an active scheme (sale_price missing/stale)
                if (ns > 0 && p.on_sale == false) return true;

                return false;
            }
            catch { return true; }
        }

        // Update UI after products are loaded
        private async Task UpdateUIAfterProductsLoaded(List<Products> products, bool debugSingle = false, CancellationToken cancellationToken = default)
        {
            try
            {
                var zeroPriceProducts = new List<string>();
                var schemeDiagnostics = new List<string>();
                var stats = new SyncRunStats { Total = products.Count };
                _batchFailureLog.Clear();
                _updateSw.Restart();
                lblProducts.Text = products.Count.ToString();
                progressBar2.Maximum = products.Count;
                progressBar2.Value = 0;

                if (products.Count > 0)
                {
                    using (var con = new SqlConnection(
                               $@"Server={Servername};Database={DataBase};User ID={id};Password={pass};"))
                    using (var externalCon = new SqlConnection($@"Server={ServerNameExternal};Database={db};User ID={id};Password={pass2};"))
                    {
                        con.Open();
                        externalCon.Open();
                        using (var insertCmd = CreateUpdatedProductsInsertCommand(externalCon))
                        {

                        // Prefetch Focus mapping once in chunks
                        var numericSkus = products.Select(p =>
                        {
                            int x;
                            if (IsGtin(p._custom_skn)) return null;
                            return int.TryParse(p._custom_skn, out x) ? (int?)x : null;
                        }).Where(x => x.HasValue).Select(x => x.Value).Distinct().ToList();
                        var mappings = LoadSyncMappings(externalCon);
                        var focusMap = LoadFocusProductInfoMap(con, numericSkus
                            .Concat(mappings.Values.Where(m => m.MasterId.HasValue).Select(m => m.MasterId.Value)));

                        // Price-only brands: model-based lookup, also used when the linked MasterId has no sell price (e.g. AC COM unit)
                        var priceOnlySkus = products
                            .Where(p => IsPriceOnlyBrand(p.Name, null))
                            .Select(p => p.sku)
                            .Where(s => !string.IsNullOrWhiteSpace(s))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();
                        var focusByModelMap = LoadFocusProductInfoByModelMap(con, priceOnlySkus);

                        // Prefetch sell prices + active schemes (SQL) — major speedup vs per-item COM/SQL
                        var allMasterIds = focusMap.Keys
                            .Concat(focusByModelMap.Values.Select(v => v.MasterId))
                            .Distinct()
                            .ToList();
                        var priceMap = LoadFocusSellPriceMap(con, allMasterIds);
                        var schemeMap = LoadFocusSchemeMap(con, allMasterIds);
                        lblStatus.Text = $"تم تجهيز الأسعار/العروض ({priceMap.Count} سعر، {schemeMap.Count} عرض). جاري التحديث...";

                        for (var i = 0; i < products.Count; i++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            // Yield every item: per-product Focus COM stock reads take ~2s on the UI thread,
                            // and Windows kills the app as hung if messages aren't pumped for ~5s.
                            await Task.Yield();

                            var product = products[i];
                            try
                            {
                                var progressFolder = ResolveSyncReportFolder();
                                Directory.CreateDirectory(progressFolder);
                                File.AppendAllText(
                                    Path.Combine(progressFolder, $"sync-progress-{DateTime.Now:yyyyMMdd}.log"),
                                    $"{DateTime.Now:HH:mm:ss} | {i + 1}/{products.Count} | id={product.id}{Environment.NewLine}",
                                    Encoding.UTF8);
                            }
                            catch { }
                            try
                            {

                            // Skip excluded categories early to avoid costly COM/SQL calls
                            if (IsExcludedByCategory(product))
                            {
                                stats.SkippedExcluded++;
                                progressBar2.Value = Math.Min(progressBar2.Maximum, i + 1);
                                continue;
                            }

                            // Throttle UI highlight to reduce overhead; never steal focus while user types in txtsku
                            if (i % _uiRefreshEvery == 0 && !ShouldSkipGridUiUpdates())
                            {
                                try
                                {
                                    grdproduct.ClearSelection();
                                    if (i >= 0 && i < grdproduct.Rows.Count)
                                    {
                                        var rowToSelect = grdproduct.Rows[i];
                                        rowToSelect.Selected = true;
                                        grdproduct.CurrentCell = rowToSelect.Cells[0];
                                        rowToSelect.DefaultCellStyle.BackColor = Color.LightGoldenrodYellow;
                                        rowToSelect.DefaultCellStyle.ForeColor = Color.Black;
                                    }
                                }
                                catch { }

                                // ETA
                                var done = i;
                                var total = products.Count;
                                if (done > 0)
                                {
                                    var elapsed = _updateSw.Elapsed;
                                    var perItem = TimeSpan.FromTicks(elapsed.Ticks / done);
                                    var remaining = total - done;
                                    var eta = TimeSpan.FromTicks(perItem.Ticks * remaining);
                                    lblStatus.Text = $"يتم التحديث... اكتمل {done}/{total}. الوقت المنقضي {elapsed:mm\\:ss}، المتوقع {eta:mm\\:ss}";
                                }

                                lblcurrentRow.Text = i.ToString();
                                lblcurrentRow.Update();
                            }

                            SyncMapping mapping = null;
                            if (int.TryParse(product.id, out var siteProductId))
                                mappings.TryGetValue(siteProductId, out mapping);

                            FocusProductInfo info = null;
                            int masterId;
                            if (mapping != null)
                            {
                                // Fixed mapping wins over SKU/barcode guessing
                                if (mapping.MasterId.HasValue)
                                    focusMap.TryGetValue(mapping.MasterId.Value, out info);
                            }
                            else
                            {
                                // Products without a numeric SKN on the website are left untouched.
                                // A GTIN barcode is not an SKN; those products stay linked through ProductSyncMapping.
                                if (IsGtin(product._custom_skn) || !int.TryParse(product._custom_skn, out masterId))
                                {
                                    stats.SkippedNoSkn++;
                                    if (stats.NoSknRows.Count < 200)
                                    {
                                        stats.NoSknRows.Add(new SyncReportRow
                                        {
                                            ProductId = product.id,
                                            Sku = product.sku,
                                            Status = product.status,
                                            Note = "لا يوجد SKN على الموقع"
                                        });
                                    }
                                    continue;
                                }

                                focusMap.TryGetValue(masterId, out info);

                                // Price-only brands: linked item has no price -> resolve by model (prefers priced FAN unit)
                                if (info != null && !priceMap.ContainsKey(info.MasterId)
                                    && focusByModelMap.TryGetValue(BarcodeKey(product.sku), out var byModel)
                                    && byModel.SellPrice > 0)
                                {
                                    info = byModel;
                                }
                            }

                            if (info == null)
                            {
                                stats.SkippedUnlinked++;
                                continue;
                            }
                            masterId = info.MasterId;

                            var priceOnly = mapping != null
                                ? mapping.SyncStock == false
                                : IsPriceOnlyBrand(product.Name, info.Name);
                            var syncPrice = mapping?.SyncPrice ?? true;

                            // Update product info from Focus
                            product._custom_skn = info.MasterId.ToString();
                            product.Name = info.Name;

                            bool trackStock = mapping != null
                                ? (mapping.SyncStock ?? product.manage_stock)
                                : (product.manage_stock && !priceOnly);

                            // Price: prefer prefetched SQL sell rate; COM fallback only if missing
                            double saleingprice = 0;
                            if (syncPrice && (!priceMap.TryGetValue(masterId, out saleingprice) || saleingprice <= 0))
                            {
                                try
                                {
                                    var r = frs.Open(1, 0, masterId, DateTime.Now);
                                    if (r != null)
                                    {
                                        saleingprice = frs.GetRate(0);
                                        frs.Close();
                                    }
                                }
                                catch (Exception ex)
                                {
                                    Console.WriteLine($"FRateMaster fallback failed for {masterId}: {ex.Message}");
                                }
                            }

                            if (saleingprice <= 0)
                            {
                                if (syncPrice)
                                {
                                    stats.ZeroPrice++;
                                    zeroPriceProducts.Add($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} | sku={info.BarcodeYH} | masterId={masterId} | name={info.Name}");
                                }
                                // Keep existing site price — never overwrite with 0 / force draft
                                double keepPrice;
                                if (double.TryParse(product.regular_price, NumberStyles.Any, CultureInfo.InvariantCulture, out keepPrice) && keepPrice > 0)
                                    saleingprice = keepPrice / 1.15; // stored later as * vat again
                                else if (double.TryParse(product.price, NumberStyles.Any, CultureInfo.InvariantCulture, out keepPrice) && keepPrice > 0)
                                    saleingprice = keepPrice / 1.15;
                                else
                                    continue; // nothing useful to sync
                            }

                            double pQty = 0; double avgVal = 0;
                            List<string> warehouses = null;
                            if (trackStock)
                            {
                                try
                                {
                                    warehouses = ProcessStockFast(masterId, info.Name, info.BarcodeYH, product.id, ref pQty, ref avgVal);
                                }
                                catch (Exception ex)
                                {
                                    Console.WriteLine($"Stock failed for {masterId}: {ex.Message}");
                                    pQty = product.stock_quantity ?? 0; // keep current qty on COM error
                                }

                                // Never push Focus zero-stock over site qty — price sync must not force out-of-stock
                                var currentQty = product.stock_quantity ?? 0;
                                if (pQty <= 0 && currentQty > 0)
                                    pQty = currentQty;
                            }

                            // Prepare values for site and compare with current
                            var vat = 1.15;
                            var regularWithVat = saleingprice * vat;

                            Tuple<decimal, string> scheme;
                            if (!syncPrice)
                            {
                                // SyncPrice off: keep the site's current sale price as-is
                                double siteSale;
                                scheme = double.TryParse(product.sale_price, NumberStyles.Any, CultureInfo.InvariantCulture, out siteSale) && siteSale > 0
                                    ? Tuple.Create((decimal)(siteSale / vat), "Site")
                                    : Tuple.Create(0m, "K/n");
                            }
                            else if (!schemeMap.TryGetValue(masterId, out scheme) || scheme == null)
                                scheme = Tuple.Create(0m, "K/n");

                            var schemeRateWithVat = scheme.Item1 * (decimal)vat;
                            if (scheme.Item1 <= 0)
                            {
                                // skip noisy per-item logs when prefetched map already covers actives
                            }
                            else if (regularWithVat > 0 && (double)schemeRateWithVat >= regularWithVat - 0.1)
                            {
                                schemeDiagnostics.Add($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} | sku={info.BarcodeYH} | masterId={masterId} | name={info.Name} | reason=sale>={regularWithVat:F1} (schemeRate={scheme.Item1}, schemeWithVat={schemeRateWithVat:F1}, regularWithVat={regularWithVat:F1}, schemeName={scheme.Item2})");
                                schemeRateWithVat = 0; // Woo rejects sale_price >= regular_price
                            }

                            var warehouseStr = (trackStock && warehouses != null && warehouses.Count > 0) ? string.Join(", ", warehouses) : null;

                            // Save record with regular_price and SchemeName and saleprice and warehouse
                            UpdatetableRecord(insertCmd, info.BarcodeYH, pQty.ToString(CultureInfo.InvariantCulture), product.id, info.Name, info.MasterId.ToString(),
                                regularWithVat.ToString("F1", CultureInfo.InvariantCulture), scheme.Item2,
                                schemeRateWithVat > 0 ? schemeRateWithVat.ToString("F1", CultureInfo.InvariantCulture) : null,
                                warehouseStr);

                            var siteBarcode = product.barcode;
                            if (!ShouldIncludeUpdate(product, trackStock, priceOnly, pQty, regularWithVat, schemeRateWithVat))
                            {
                                stats.SkippedUnchanged++;
                            }
                            else if (syncPrice && IsSuspiciousPriceChange(product, regularWithVat, out var sitePriceBefore, out var changePercent))
                            {
                                stats.SkippedSuspiciousPrice++;
                                stats.SuspiciousPriceRows.Add(new SyncReportRow
                                {
                                    ProductId = product.id,
                                    Sku = product.sku,
                                    MasterId = masterId.ToString(CultureInfo.InvariantCulture),
                                    SitePrice = sitePriceBefore.ToString("F2", CultureInfo.InvariantCulture),
                                    FocusPrice = regularWithVat.ToString("F2", CultureInfo.InvariantCulture),
                                    ChangePercent = changePercent.ToString("F1", CultureInfo.InvariantCulture),
                                    Status = product.status,
                                    Note = $"تجاوز حد {_maxPriceChangePercent:0.##}%"
                                });
                            }
                            else
                            {
                                AddUpdateToBatch(
                                    product.id,
                                    trackStock ? pQty : 0,
                                    regularWithVat,
                                    schemeRateWithVat,
                                    product._custom_skn,
                                    trackStock,
                                    product.stock_quantity,
                                    product.status,
                                    priceOnly,
                                    siteBarcode);
                                stats.Updated++;
                                stats.UpdatedRows.Add(new SyncReportRow
                                {
                                    ProductId = product.id,
                                    Sku = product.sku,
                                    MasterId = product._custom_skn,
                                    SitePrice = product.regular_price,
                                    FocusPrice = regularWithVat.ToString("F2", CultureInfo.InvariantCulture),
                                    SalePrice = schemeRateWithVat > 0
                                        ? schemeRateWithVat.ToString("F2", CultureInfo.InvariantCulture)
                                        : string.Empty,
                                    Stock = trackStock
                                        ? pQty.ToString("0.##", CultureInfo.InvariantCulture)
                                        : (product.stock_quantity ?? 0).ToString(CultureInfo.InvariantCulture),
                                    Status = product.status,
                                    Note = trackStock ? "سعر+مخزون" : "سعر فقط"
                                });
                            }

                            // Flush batch every _batchSize products
                            if (_pendingBatch.Count >= _batchSize)
                            {
                                await SendBatchUpdatesAsync();
                            }

                            if (i % _uiRefreshEvery == 0)
                                progressBar2.Value = Math.Min(progressBar2.Maximum, i + 1);

                            if (i % _uiRefreshEvery == 0 && !ShouldSkipGridUiUpdates())
                            {
                                try
                                {
                                    if (i >= 0 && i < grdproduct.Rows.Count)
                                    {
                                        var processedRow = grdproduct.Rows[i];
                                        processedRow.DefaultCellStyle.BackColor = Color.White;
                                        processedRow.DefaultCellStyle.ForeColor = Color.Black;
                                    }
                                }
                                catch { }
                            }
                            }
                            catch (Exception ex)
                            {
                                try
                                {
                                    var folder = ResolveSyncReportFolder();
                                    Directory.CreateDirectory(folder);
                                    File.AppendAllText(
                                        Path.Combine(folder, $"sync-errors-{DateTime.Now:yyyyMMdd}.log"),
                                        $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} | product {product?.id} | {ex}{Environment.NewLine}",
                                        Encoding.UTF8);
                                }
                                catch { }
                            }
                        }

                        progressBar2.Value = progressBar2.Maximum;
                        }
                    }

                    // Flush any remaining updates
                    await SendBatchUpdatesAsync();

                    if (schemeDiagnostics.Count > 0)
                    {
                        try
                        {
                            var logPath = Path.Combine(Application.StartupPath, $"scheme-sale-diagnostic-{DateTime.Now:yyyyMMdd-HHmmss}.log");
                            var lines = new List<string>
                            {
                                $"Scheme/sale price diagnostic report - {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                                $"Total products without valid sale price: {schemeDiagnostics.Count}",
                                "format: timestamp | sku | masterId | name | reason",
                                "------------------------------------------------------------"
                            };
                            lines.AddRange(schemeDiagnostics);
                            File.WriteAllLines(logPath, lines, Encoding.UTF8);
                            Console.WriteLine($"Scheme sale report saved: {logPath}");
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine("Failed to write scheme sale report: " + ex.Message);
                        }
                    }

                    if (zeroPriceProducts.Count > 0)
                    {
                        try
                        {
                            var logPath = Path.Combine(Application.StartupPath, $"zero-price-products-{DateTime.Now:yyyyMMdd-HHmmss}.log");
                            var lines = new List<string>
                            {
                                $"Zero price diagnostic report - {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                                $"Total products with Focus base price <= 0: {zeroPriceProducts.Count}",
                                "format: timestamp | sku | masterId | name",
                                "------------------------------------------------------------"
                            };
                            lines.AddRange(zeroPriceProducts);
                            File.WriteAllLines(logPath, lines, Encoding.UTF8);
                            Console.WriteLine($"Zero price report saved: {logPath}");
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine("Failed to write zero price report: " + ex.Message);
                        }
                    }

                    if (_batchFailureLog.Count > 0)
                    {
                        try
                        {
                            var logPath = Path.Combine(Application.StartupPath, $"batch-update-failures-{DateTime.Now:yyyyMMdd-HHmmss}.log");
                            var lines = new List<string>
                            {
                                $"WooCommerce batch/PUT failure report - {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                                $"Total failures/retries logged: {_batchFailureLog.Count}",
                                "------------------------------------------------------------"
                            };
                            lines.AddRange(_batchFailureLog);
                            File.WriteAllLines(logPath, lines, Encoding.UTF8);
                            Console.WriteLine($"Batch failure report saved: {logPath}");
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine("Failed to write batch failure report: " + ex.Message);
                        }
                    }

                    _updateSw.Stop();
                    var reportPath = WriteSyncReport(stats, _updateSw.Elapsed, debugSingle);
                    lblStatus.Text = $"اكتمل التحديث في {_updateSw.Elapsed:mm\\:ss}.";
                    if (!string.IsNullOrWhiteSpace(reportPath))
                        Console.WriteLine("Sync report saved: " + reportPath);

                    _processExitCode = _batchFailureLog.Count > 0 || stats.SkippedSuspiciousPrice > 0 ? 2 : 0;

                    if (!debugSingle || _autoMode)
                    {
                        #region SendNoti
                        var hubConnection = new HubConnection("https://www.b50.app/");
                        var hubProxy = hubConnection.CreateHubProxy("NewOrder");
                        try
                        {
                            await hubConnection.Start();
                            await hubProxy.Invoke("SendNotification",
                                $"Products Update done. updated={stats.Updated}, noSkn={stats.SkippedNoSkn}, suspicious={stats.SkippedSuspiciousPrice}, total={products.Count}");
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine("Failed to send notification: " + ex.Message);
                        }
                        finally
                        {
                            hubConnection.Stop();
                        }
                        #endregion

                        Environment.ExitCode = _processExitCode;
                        Application.ExitThread();
                        Application.Exit();
                    }
                }
                else
                {
                    _updateSw.Stop();
                    WriteSyncReport(stats, _updateSw.Elapsed, debugSingle);
                    lblStatus.Text = "لا توجد منتجات للتحديث.";
                    if (_autoMode)
                    {
                        Environment.ExitCode = 0;
                        Application.ExitThread();
                        Application.Exit();
                    }
                }
            }
            catch (Exception ex)
            {
                _processExitCode = 1;
                Environment.ExitCode = 1;
                try
                {
                    var folder = ResolveSyncReportFolder();
                    Directory.CreateDirectory(folder);
                    File.AppendAllText(
                        Path.Combine(folder, $"sync-errors-{DateTime.Now:yyyyMMdd}.log"),
                        $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} | {ex}{Environment.NewLine}",
                        Encoding.UTF8);
                }
                catch { }
                ShowError("An error occurred: " + ex.Message);
                if (_autoMode)
                {
                    Application.ExitThread();
                    Application.Exit();
                }
            }
        }


        public void SendToAdmin(string Mobile, string Content)
        {
            var taqnyt = new Taqnyat.Taqnyat();
            var bearer = "a4b09355b53a23b9b5fba5d2e415ed94";
            var sender2 = "BUKHMSEN";

            var message = taqnyt.SendMessage(bearer, Mobile, sender2, Content);

            Console.WriteLine(message);
        }


        private bool _syncInProgress;

        public async Task getproducts(int? number)
        {
            if (_syncInProgress)
                return;

            _syncInProgress = true;
            _fullUpdateCts?.Cancel();
            _fullUpdateCts?.Dispose();
            _fullUpdateCts = new CancellationTokenSource();
            var token = _fullUpdateCts.Token;

            try
            {
                await LoadProductsIntoDataGridViewAsync(token);
            }
            catch (OperationCanceledException)
            {
                lblStatus.Text = @"تم إيقاف التحديث.";
            }
            catch (Exception ex)
            {
                Environment.ExitCode = 1;
                try
                {
                    var folder = ResolveSyncReportFolder();
                    Directory.CreateDirectory(folder);
                    File.AppendAllText(
                        Path.Combine(folder, $"sync-errors-{DateTime.Now:yyyyMMdd}.log"),
                        $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} | getproducts | {ex}{Environment.NewLine}",
                        Encoding.UTF8);
                }
                catch { }
                ShowError("An error occurred: " + ex.Message);
                if (_autoMode)
                {
                    Application.ExitThread();
                    Application.Exit();
                }
            }
            finally
            {
                _syncInProgress = false;
            }
        }

        private async void btnupdate_Click(object sender, EventArgs e)
        {
            try
            {
                await getproducts(Settings.Default.pagenumbering > 0 ? Settings.Default.pagenumbering : 1);
            }
            catch (Exception ex)
            {
                MessageBox.Show("An error occurred: " + ex.Message);
            }
        }

        private void ProcessStock(DataRow row, ref double PQty, ref double AvgVal, string productId)
        {
            // Ordered store rules with names and minimum buffer
            var storeRules = new List<(int StoreId, string StoreName, int MinBuffer)>
            {
                (354157, "Online Store Hassa", 0),
                (111, "MAIN STORE-OK", 0),
                (5, "Maisam store", 2),
                (24, "HOFUFSTORE-OK", 1),
                (91, "Zahran Shop", 2),
                (354177, "FRDUSE", 2),
                (89, "Techno 60ST", 2),
                (92, "Khaldia Store", 1),
                (20, "Qatef Store", 2),
                (16, "Ali2 Shop", 2),
                (127, "Mjbmega Store", 2),
                (354174, "Ryadh", 1),
                (1114, "H Mega Hasa", 2),
                (14, "Usra-OK", 2),
                (354178, "Khbar Store", 2),
                (7398, "Menezla Store", 2)
            };

            // Ensure that MasterId is correctly assigned
            var masterId = row["MasterId"].ToString();

            double totalPQty = 0;

            foreach (var rule in storeRules)
            {
                double storePQty = 0;
                double storeAvgVal = 0;

                // Get stock information for the current store
                fr.GetStockOn(Convert.ToInt32(masterId), DateTime.Now.Date, rule.StoreId, ref storePQty, ref storeAvgVal);

                if (storePQty >= rule.MinBuffer)
                {
                    totalPQty += Math.Max(0, storePQty - rule.MinBuffer);
                }
            }

            // Update the reference parameter PQty with the total adjusted quantity
            PQty = totalPQty;
            // Note: record insert moved to caller where we know prices/scheme
        }


        // Helper: check available qty on FOCUS by SKN (MasterId)
        public bool HasSufficientQty(string skn, double requestedQty, out double availableQty)
        {
            availableQty = 0;
            if (!int.TryParse(skn, out var masterId)) return false;
            availableQty = ComputeAvailableQty(masterId);
            return availableQty >= requestedQty;
        }

        // Compute total available quantity across stores minus min buffer
        private double ComputeAvailableQty(int masterId)
        {
            // Store rules: (StoreId, MinQtyBuffer)
            var storeRules = new List<Tuple<int, int>>
            {
                Tuple.Create(354157, 0), // Online Store Hassa
                Tuple.Create(111, 0),    // MAIN STORE-OK
                Tuple.Create(5, 2),
                Tuple.Create(24, 1),
                Tuple.Create(91, 2),
                Tuple.Create(354177, 2),
                Tuple.Create(89, 2),
                Tuple.Create(92, 1),
                Tuple.Create(20, 2),
                Tuple.Create(16, 2),
                Tuple.Create(127, 2),
                Tuple.Create(354174, 1),
                Tuple.Create(1114, 2),
                Tuple.Create(14, 2),
                Tuple.Create(354178, 2),
                Tuple.Create(7398, 2)
            };

            double total = 0;
            foreach (var rule in storeRules)
            {
                var storeId = rule.Item1;
                var minBuffer = rule.Item2;
                double qty = 0;
                double avg = 0;
                try
                {
                    fr.GetStockOn(masterId, DateTime.Now.Date, storeId, ref qty, ref avg);
                    var usable = qty - minBuffer;
                    if (usable > 0) total += usable;
                }
                catch
                {
                    // ignore store errors and continue
                }
            }
            return total;
        }


        // Synchronous version kept for fallback (when product ID is not numeric)
        // When trackStock is false: update prices only; leave StockQuantity / ManageStock unchanged.
        public void UpdateProduct(string ProductId, double wqty, double _saleingprice, string SKN, bool trackStock = true, decimal schemeRateWithVat = -1)
        {
            var vat = 1.15;
            var saleingprice = _saleingprice * vat;
            decimal rateWithVat;
            if (schemeRateWithVat >= 0)
            {
                rateWithVat = schemeRateWithVat;
            }
            else
            {
                var result1 = GetSchemeDetails(con, SKN);
                rateWithVat = result1.Item1 * (decimal)vat;
            }

            try
            {
                using (var connection = new SqlConnection($@"Server={ServerNameExternal};Database=NovaShopDB;Integrated Security=false;User ID={id};Password={pass2};Encrypt=True;TrustServerCertificate=True"))
                {
                    connection.Open();

                    decimal finalPrice = (decimal)saleingprice;
                    if (rateWithVat > 0 && rateWithVat < finalPrice)
                    {
                        finalPrice = rateWithVat;
                    }

                    // manage_stock off → price-only UPDATE (do not touch stock columns)
                    var query = trackStock
                        ? @"
                        UPDATE Products
                        SET Price = @Price,
                            DiscountPrice = @DiscountPrice,
                            FinalPrice = @FinalPrice,
                            StockQuantity = @StockQuantity,
                            ManageStock = @ManageStock,
                            Barcode = @Barcode,
                            UpdatedAt = @UpdatedAt
                        WHERE ProductId = @ProductId"
                        : @"
                        UPDATE Products
                        SET Price = @Price,
                            DiscountPrice = @DiscountPrice,
                            FinalPrice = @FinalPrice,
                            Barcode = @Barcode,
                            UpdatedAt = @UpdatedAt
                        WHERE ProductId = @ProductId";

                    using (var cmd = new SqlCommand(query, connection))
                    {
                        cmd.Parameters.AddWithValue("@ProductId", Convert.ToInt32(ProductId));
                        cmd.Parameters.AddWithValue("@Price", saleingprice);
                        cmd.Parameters.AddWithValue("@DiscountPrice", rateWithVat > 0 ? (object)rateWithVat : DBNull.Value);
                        cmd.Parameters.AddWithValue("@FinalPrice", finalPrice);
                        if (trackStock)
                        {
                            cmd.Parameters.AddWithValue("@StockQuantity", wqty);
                            cmd.Parameters.AddWithValue("@ManageStock", true);
                        }
                        cmd.Parameters.AddWithValue("@Barcode", SKN ?? string.Empty);
                        cmd.Parameters.AddWithValue("@UpdatedAt", DateTime.UtcNow);

                        cmd.ExecuteNonQuery();
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"An error occurred while updating the product: {ex.Message}");
            }
        }

        public async Task UpdateProductChangeStatus(string ProductId)
        {
            try
            {
                using (var connection = new SqlConnection($@"Server={ServerNameExternal};Database=NovaShopDB;Integrated Security=false;User ID={id};Password={pass2};Encrypt=True;TrustServerCertificate=True"))
                {
                    await connection.OpenAsync();
                    var query = @"
                        UPDATE Products
                        SET Status = 'draft',
                            IsActive = 0,
                            UpdatedAt = @UpdatedAt
                        WHERE ProductId = @ProductId";

                    using (var cmd = new SqlCommand(query, connection))
                    {
                        cmd.Parameters.AddWithValue("@ProductId", Convert.ToInt32(ProductId));
                        cmd.Parameters.AddWithValue("@UpdatedAt", DateTime.UtcNow);
                        await cmd.ExecuteNonQueryAsync();
                    }
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"An error occurred while setting product status to draft: {ex.Message}");
            }
        }

        private SqlCommand CreateUpdatedProductsInsertCommand(SqlConnection externalConnection)
        {
            var cmdds = new SqlCommand(
                "INSERT INTO UpdatedProducts (SKU, QTY, isdate, Productid, name, time, SKN, regular_price, SchemeName, saleprice, warehouse) " +
                "VALUES (@SKU, @QTY, @isdate, @Productid, @name, @time, @SKN, @regular_price, @SchemeName, @saleprice, @warehouse)",
                externalConnection);

            cmdds.Parameters.Add(new SqlParameter("@SKU", SqlDbType.VarChar, 50));
            cmdds.Parameters.Add(new SqlParameter("@QTY", SqlDbType.VarChar, 50));
            cmdds.Parameters.Add(new SqlParameter("@isdate", SqlDbType.Date));
            cmdds.Parameters.Add(new SqlParameter("@Productid", SqlDbType.VarChar, 300));
            cmdds.Parameters.Add(new SqlParameter("@name", SqlDbType.VarChar, 200));
            cmdds.Parameters.Add(new SqlParameter("@time", SqlDbType.VarChar, 50));
            cmdds.Parameters.Add(new SqlParameter("@SKN", SqlDbType.VarChar, 50));
            cmdds.Parameters.Add(new SqlParameter("@regular_price", SqlDbType.VarChar, 50));
            cmdds.Parameters.Add(new SqlParameter("@SchemeName", SqlDbType.VarChar, 50));
            cmdds.Parameters.Add(new SqlParameter("@saleprice", SqlDbType.VarChar, 50));
            cmdds.Parameters.Add(new SqlParameter("@warehouse", SqlDbType.VarChar, 50));
            return cmdds;
        }

        private void UpdatetableRecord(SqlCommand cmdds, string sku, string qtys, string proid, string proname, string SKN, string regularPrice, string schemeName, string salePrice, string warehouse)
        {
            cmdds.Parameters["@SKU"].Value = (object)sku ?? DBNull.Value;
            cmdds.Parameters["@QTY"].Value = (object)qtys ?? DBNull.Value;
            cmdds.Parameters["@isdate"].Value = DateTime.Now.Date;
            cmdds.Parameters["@Productid"].Value = (object)proid ?? DBNull.Value;
            cmdds.Parameters["@name"].Value = (object)proname ?? DBNull.Value;
            cmdds.Parameters["@time"].Value = DateTime.Now.ToString("HH:mm:ss");
            cmdds.Parameters["@SKN"].Value = (object)SKN ?? DBNull.Value;
            cmdds.Parameters["@regular_price"].Value = (object)regularPrice ?? DBNull.Value;
            cmdds.Parameters["@SchemeName"].Value = (object)schemeName ?? DBNull.Value;
            cmdds.Parameters["@saleprice"].Value = (object)salePrice ?? DBNull.Value;
            cmdds.Parameters["@warehouse"].Value = (object)warehouse ?? DBNull.Value;

            try
            {
                cmdds.ExecuteNonQuery();
            }
            catch (Exception ex)
            {
                Console.WriteLine("DB insert error: " + ex.Message);
            }
        }

        public void UpdatetableRecord(string sku, string qtys, string proid, string proname, string SKN, string regularPrice, string schemeName, string salePrice, string warehouse)
        {
            using (var cons = new SqlConnection($"Server={ServerNameExternal};Database={db};User ID={id};Password={pass2};"))
            {
                cons.Open();
                using (var cmdds = CreateUpdatedProductsInsertCommand(cons))
                {
                    UpdatetableRecord(cmdds, sku, qtys, proid, proname, SKN, regularPrice, schemeName, salePrice, warehouse);
                }
            }
        }

        private void btnnumber_Click(object sender, EventArgs e)
        {
            var mynumber = Convert.ToInt32(txtpagenumber.Text);
            getproducts(mynumber);
        }

        private void txtpagenumber_TextChanged(object sender, EventArgs e)
        {
            Settings.Default.pagenumbering = Convert.ToInt32(txtpagenumber.Text);
            Settings.Default.Save();
        }

        private void FRM_Updatewebsite_Load(object sender, EventArgs e)
        {
            lblStatus.Text = @"جاري التحضير — سيتم تحميل المنتجات ثم التحديث تلقائيًا...";
        }

        private void FRM_Updatewebsite_Shown(object sender, EventArgs e)
        {
            txtsku.Enabled = true;
            txtsku.ReadOnly = false;

            if (_autoUpdateStarted) return;
            _autoUpdateStarted = true;

            // Optional "--filter=<text>" launch argument: update only matching products (same as typing in txtsku).
            // With "--auto"/"--silent" the app always exits after the run (for Task Scheduler).
            var filterArg = Environment.GetCommandLineArgs()
                .FirstOrDefault(a => a.StartsWith("--filter=", StringComparison.OrdinalIgnoreCase));
            if (filterArg != null)
                txtsku.Text = filterArg.Substring("--filter=".Length);

            if (_autoMode)
            {
                try
                {
                    WindowState = FormWindowState.Minimized;
                    ShowInTaskbar = false;
                }
                catch { }
            }

            // After the form is shown: fetch all products from WooCommerce, then run the update.
            BeginInvoke(new Action(() =>
            {
                var page = Settings.Default.pagenumbering > 0 ? Settings.Default.pagenumbering : 1;
                _ = getproducts(page);
            }));
        }

        private void progressBar1_Click(object sender, EventArgs e)
        {
            var frm = new FRM_Config();
            frm.ShowDialog();
        }

        private void linkLabel1_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            txtsku.Focus();
            txtsku.SelectAll();
        }

        private void txtsku_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter) return;

            e.SuppressKeyPress = true;
            var filter = (txtsku?.Text ?? string.Empty).Trim();
            if (!string.IsNullOrWhiteSpace(filter))
            {
                _ = RunSkuSearchAsync();
            }
            else
            {
                getproducts(Settings.Default.pagenumbering > 0 ? Settings.Default.pagenumbering : 1);
            }
        }

        private bool ShouldSkipGridUiUpdates()
        {
            return txtsku != null && (txtsku.Focused || ActiveControl == txtsku);
        }

        private async Task RunSkuSearchAsync()
        {
            _fullUpdateCts?.Cancel();
            _skuSearchCts?.Cancel();
            _skuSearchCts?.Dispose();
            _skuSearchCts = new CancellationTokenSource();
            var token = _skuSearchCts.Token;

            try
            {
                await UpdateOnlySkuAsync(token);
            }
            catch (OperationCanceledException)
            {
                // User started a new search or closed the form.
            }
            catch (Exception ex)
            {
                MessageBox.Show("An error occurred: " + ex.Message);
            }
        }

        #region iniFocustVar
        public string sCompCode;
        public int seqId;
        public CompanyDetails cd;
        public FMaster fm;
        public Init cmp;
        public Transaction ft;
        public FReport fr;
        public FRateMaster frs;
        private int _pQty;
        #endregion

        private void progressBar2_Click(object sender, EventArgs e)
        {
        }

        public Tuple<decimal, string> GetSchemeDetails(SqlConnection sqlConnection, string productId)
        {
            var currentDate = GetFocusDate(DateTime.Now);


            var query = @"
                SELECT TOP 1
                    SchemeBody.Rate,
                    SchemeBody.BodyId,
                    SchemeBody.Id AS SchemaId,
                    SchemeHeader.SchemeName
                FROM
                    SchemeHeader
                INNER JOIN
                    SchemeBody ON SchemeHeader.Id = SchemeBody.Id
                WHERE
                    SchemeBody.Product = @ProductId
                    AND @CurrentDate BETWEEN StDate AND EndDate and RTRIM(SchemeHeader.SchemeName) like '% ON'
                ORDER BY
                    BodyId DESC";

            using (var adapter = new SqlDataAdapter(query, sqlConnection))
            {
                adapter.SelectCommand.Parameters.AddWithValue("@ProductId", productId ?? (object)DBNull.Value);
                adapter.SelectCommand.Parameters.AddWithValue("@CurrentDate", currentDate);

                var resultTable = new DataTable();
                adapter.Fill(resultTable);

                if (resultTable.Rows.Count > 0)
                {
                    var rate = Convert.ToDecimal(resultTable.Rows[0]["Rate"]);
                    var schemeName = resultTable.Rows[0]["SchemeName"].ToString();

                    if (schemeName != null && schemeName.Trim().EndsWith("ON", StringComparison.OrdinalIgnoreCase))
                    {
                        return Tuple.Create(rate, schemeName);
                    }
                    else
                    {
                        return Tuple.Create(0m, "SchemeName does not end with 'ON'");
                    }
                }
            }

            return Tuple.Create(0m, "K/n");
        }

        public static int GetFocusDate(DateTime date)
        {
            int yearPart = (date.Year - 1950) * 416;
            int monthPart = date.Month * 32;
            int dayPart = date.Day;
            return yearPart + monthPart + dayPart;
        }

        private List<string> ComputeWarehousesList(int masterId)
        {
            var storeRules = new List<(int StoreId, string StoreName, int MinBuffer)>
            {
                (354157, "Online Store Hassa", 0),
                (111, "MAIN STORE-OK", 0),
                (5, "Maisam store", 2),
                (24, "HOFUFSTORE-OK", 1),
                (91, "Zahran Shop", 2),
                (354177, "FRDUSE", 2),
                (89, "Techno 60ST", 2),
                (92, "Khaldia Store", 1),
                (20, "Qatef Store", 2),
                (16, "Ali2 Shop", 2),
                (127, "Mjbmega Store", 2),
                (354174, "Ryadh", 1),
                (1114, "H Mega Hasa", 2),
                (14, "Usra-OK", 2),
                (354178, "Khbar Store", 2),
                (7398, "Menezla Store", 2)
            };

            var list = new List<string>();
            foreach (var rule in storeRules)
            {
                double storePQty = 0, storeAvgVal = 0;
                fr.GetStockOn(masterId, DateTime.Now.Date, rule.StoreId, ref storePQty, ref storeAvgVal);
                var usable = storePQty - rule.MinBuffer;
                if (usable > 0)
                {
                    list.Add(rule.StoreName);
                }
            }
            return list;
        }

        // IDs of Woo categories to exclude from updates (user setting: ExcludedCategoryIds, comma-separated)
        private readonly HashSet<long> _excludedCategoryIds = new HashSet<long>(
            ((BU50_API.Properties.Settings.Default.ExcludedCategoryIds ?? string.Empty)
                .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                .Select(s => { long x; return long.TryParse(s.Trim(), out x) ? x : (long?)null; })
                .Where(x => x.HasValue)
                .Select(x => x.Value)
        );

        // Names of Woo categories to exclude from updates (optional fallback)
        private readonly HashSet<string> _excludedCategories = new HashSet<string>(
            ((BU50_API.Properties.Settings.Default.ExcludedCategories ?? string.Empty).Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                .Select(s => s.Trim().ToLowerInvariant())
        );

        private bool IsExcludedByCategory(Products p)
        {
            if (_excludedCategoryIds != null && _excludedCategoryIds.Count > 0)
            {
                if (p.Categories != null && p.Categories.Any(c => _excludedCategoryIds.Contains(c.Id))) return true;
                if (p.Categorie != null && _excludedCategoryIds.Contains((long)p.Categorie.id)) return true;
                return false;
            }

            if (_excludedCategories == null || _excludedCategories.Count == 0) return false;
            var names = new List<string>();
            if (p.Categories != null)
            {
                foreach (var c in p.Categories)
                {
                    if (!string.IsNullOrWhiteSpace(c.Name)) names.Add(c.Name);
                }
            }
            else if (p.Categorie != null && !string.IsNullOrWhiteSpace(p.Categorie.name))
            {
                names.Add(p.Categorie.name);
            }
            return names.Any(n => _excludedCategories.Contains(n.Trim().ToLowerInvariant()));
        }

        // Update only the product specified in txtsku (SKU/ID/SKN); triggered by Enter key.
        private async Task UpdateOnlySkuAsync(CancellationToken cancellationToken = default)
        {
            var products = await FetchAllProductsAsync(cancellationToken); // respects txtsku filter
            cancellationToken.ThrowIfCancellationRequested();
            if (products == null || products.Count == 0)
            {
                MessageBox.Show("Product not found for the given input.");
                return;
            }
            // Process only this list
            await UpdateUIAfterProductsLoaded(products, true, cancellationToken);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            try
            {
                _skuSearchCts?.Cancel();
                _skuSearchCts?.Dispose();
                _fullUpdateCts?.Cancel();
                _fullUpdateCts?.Dispose();
                ReleaseComObjectSafely(fr);
                ReleaseComObjectSafely(frs);
                ReleaseComObjectSafely(ft);
                ReleaseComObjectSafely(fm);
                ReleaseComObjectSafely(cd);
                ReleaseComObjectSafely(cmp);
            }
            catch
            {
                // Ignore COM release errors during shutdown.
            }

            base.OnFormClosing(e);
        }

        private static void ReleaseComObjectSafely(object comObject)
        {
            if (comObject == null) return;
            if (!Marshal.IsComObject(comObject)) return;

            try
            {
                Marshal.FinalReleaseComObject(comObject);
            }
            catch
            {
                // Ignore release failures to avoid shutdown crashes.
            }
        }
    }
}