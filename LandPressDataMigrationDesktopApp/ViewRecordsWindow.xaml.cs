using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ComboBox = System.Windows.Controls.ComboBox;
using MessageBox = System.Windows.MessageBox;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;

namespace LandPressDataMigrationDesktopApp
{
    /// <summary>
    /// Interaction logic for ViewRecordsWindow.xaml
    /// Side-by-Side Master-Detail View for migrated land records in DLRSLSINF_4103PRSDB:
    ///   - Left Pane: Master Khatian list (# Serial, Current Khatian, Owners, Status).
    ///   - Right Pane: All-in-one Single-Page Preview without tabs (Overview card, Owners table, Plots table, Audit card).
    ///   - Strict 7 cascading filters with 9-digit hierarchical breakdown.
    ///   - Clean display: purely administrative Bengali names without raw numeric codes.
    ///   - Full loading overlay during search and data loading.
    ///   - Proportionally scaled typography throughout.
    ///   - Direct execution of SP [dbo_lis].[SP_LIS_GET_MIGRATED_RECORDS] (zero auto-deployment).
    ///   - Serial number (#) column on the far left of all DataGrids.
    ///   - UTF-8 BOM CSV exports for Master list and complete detailed records.
    /// </summary>
    public partial class ViewRecordsWindow : Window
    {
        private readonly string? _coreConnectionString;
        private List<AreaHierarchyItem> _allAreaItems = new();
        private List<SurveyItem> _allSurveyItems = new();
        private DataSet? _dsRecords;
        private DataSet? _dsFixedRecords;
        private Dictionary<string, List<DataRowView>> _ownersByKhatianRaw = new(StringComparer.Ordinal);
        private Dictionary<string, List<DataRowView>> _plotsByKhatianRaw = new(StringComparer.Ordinal);
        private Dictionary<string, List<DataRowView>>? _ownersByKhatianFixed;
        private Dictionary<string, List<DataRowView>>? _plotsByKhatianFixed;
        private DataRowView? _pendingKhatianRow;
        private bool _isSoftwareViewDirty = false;
        private bool _isKhatianViewDirty = false;
        private string? _lastQrPayload;
        private bool _isPopulatingDropdowns = false;
        private bool _isFullscreenMode = false;
        private bool _isSyncingFsSelection = false;
        private bool _isSyncingPlotsSlider = false;
        private System.Windows.Controls.ScrollViewer? _dgPlotsScrollViewer;
        private double _savedLeftColWidth = 490;
        private List<KhatianReportRow> _currentKhatianReportRows = new();

        public ViewRecordsWindow() : this(null)
        {
        }

        public ViewRecordsWindow(string? coreConnectionString)
        {
            InitializeComponent();
            _coreConnectionString = coreConnectionString;

            Loaded += ViewRecordsWindow_Loaded;
            Unloaded += ViewRecordsWindow_Unloaded;
        }

        private async void ViewRecordsWindow_Loaded(object sender, RoutedEventArgs e)
        {
            ThemeManager.ThemeChanged += OnThemeChanged;
            UpdateThemeButton();

            // Apply strict role-based access permissions (Normal users: view only, no exports/print)
            ApplyUserRolePermissions();

            if (!string.IsNullOrWhiteSpace(_coreConnectionString))
            {
                txtDbInfo.Text = "Database: DLRSLSINF_4103PRSDB (সংযুক্ত)";
                await InitializeAreaHierarchyAsync();
            }
            else
            {
                txtDbInfo.Text = "Database: সংযোগ পাওয়া যায়নি (অফলাইন মোড)";
                txtStatus.Text = "সতর্কতা: কোনো সক্রিয় ডাটাবেজ সংযোগ প্রদান করা হয়নি। ডেমো এলাকা লোড করা হচ্ছে...";
                LoadFallbackAreaHierarchy();
            }
        }

        private void ViewRecordsWindow_Unloaded(object sender, RoutedEventArgs e)
        {
            ThemeManager.ThemeChanged -= OnThemeChanged;
        }

        private void OnThemeChanged(AppTheme theme)
        {
            UpdateThemeButton();
        }

        private void UpdateThemeButton()
        {
            if (txtThemeIcon == null || txtThemeLabel == null) return;
            bool isDark = ThemeManager.CurrentTheme == AppTheme.Dark;
            txtThemeIcon.Text = isDark ? "🌙" : "☀️";
            txtThemeLabel.Text = isDark ? "Dark" : "Light";
        }

        private void BtnThemeToggle_Click(object sender, RoutedEventArgs e)
        {
            ThemeManager.ToggleTheme();
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void DgPlots_Loaded(object sender, RoutedEventArgs e)
        {
            HookPlotsScrollViewer();
        }

        private void DgPlots_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            UpdatePlotsHorizontalSliderRange();
        }

        private void HookPlotsScrollViewer()
        {
            if (_dgPlotsScrollViewer != null) return;
            _dgPlotsScrollViewer = FindVisualChild<System.Windows.Controls.ScrollViewer>(dgPlots);
            if (_dgPlotsScrollViewer != null)
            {
                _dgPlotsScrollViewer.ScrollChanged += DgPlotsScrollViewer_ScrollChanged;
                UpdatePlotsHorizontalSliderRange();
            }
        }

        private void DgPlotsScrollViewer_ScrollChanged(object sender, System.Windows.Controls.ScrollChangedEventArgs e)
        {
            UpdatePlotsHorizontalSliderRange();
        }

        private void UpdatePlotsHorizontalSliderRange()
        {
            if (_dgPlotsScrollViewer == null || slPlotsHorizontalScroll == null || pnlPlotsHorizontalSlider == null) return;

            double max = _dgPlotsScrollViewer.ScrollableWidth;
            if (max <= 1)
            {
                slPlotsHorizontalScroll.IsEnabled = false;
                slPlotsHorizontalScroll.Maximum = 1;
                slPlotsHorizontalScroll.Value = 0;
                return;
            }

            _isSyncingPlotsSlider = true;
            try
            {
                slPlotsHorizontalScroll.IsEnabled = true;
                slPlotsHorizontalScroll.Maximum = max;
                slPlotsHorizontalScroll.Value = _dgPlotsScrollViewer.HorizontalOffset;
            }
            finally
            {
                _isSyncingPlotsSlider = false;
            }
        }

        private void SlPlotsHorizontalScroll_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_isSyncingPlotsSlider) return;
            if (_dgPlotsScrollViewer == null) HookPlotsScrollViewer();
            _dgPlotsScrollViewer?.ScrollToHorizontalOffset(e.NewValue);
        }

        private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            if (parent == null) return null;
            int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
                if (child is T typedChild) return typedChild;
                var nested = FindVisualChild<T>(child);
                if (nested != null) return nested;
            }
            return null;
        }

        #region ================= LOADER FEEDBACK =================

        private void ShowLoader(string message = "অনুগ্রহ করে অপেক্ষা করুন...", string? subMessage = null)
        {
            // 1. Filter Section feedback & progress bar
            btnSearch.Content = "⏳ অনুসন্ধান হচ্ছে...";
            btnSearch.IsEnabled = false;
            btnReset.IsEnabled = false;
            searchProgressBar.Visibility = Visibility.Visible;

            // 2. Master List section inline loader
            txtListLoadingTitle.Text = message;
            txtListLoadingSub.Text = subMessage ?? "ডাটাবেজ থেকে তথ্য আনা হচ্ছে, অনুগ্রহ করে অপেক্ষা করুন...";
            pnlListLoading.Visibility = Visibility.Visible;
        }

        private void HideLoader()
        {
            // Hide filter section progress & restore buttons
            searchProgressBar.Visibility = Visibility.Collapsed;
            btnSearch.Content = "🔍 খুঁজুন / Search";
            btnSearch.IsEnabled = true;
            btnReset.IsEnabled = true;

            // Hide master list section inline loader
            pnlListLoading.Visibility = Visibility.Collapsed;
        }

        #endregion

        #region ================= AREA HIERARCHY CASCADING =================

        /// <summary>
        /// Loads all administrative area records from dbo.AREAINF and populates cascading dropdowns.
        /// </summary>
        private async Task InitializeAreaHierarchyAsync()
        {
            ShowLoader("ভৌগোলিক এলাকা তথ্য (AREAINF) লোড করা হচ্ছে...", "বিভাগ, জেলা, উপজেলা এবং মৌজার তালিকা প্রস্তুত করা হচ্ছে...");
            await Task.Delay(50);
            try
            {
                txtStatus.Text = "ভৌগোলিক এলাকা তথ্য (AREAINF) লোড করা হচ্ছে...";

                _allAreaItems = await LandRecordsViewerService.LoadAreaHierarchyAsync(_coreConnectionString!);

                try
                {
                    _allSurveyItems = await LandRecordsViewerService.LoadSurveysAsync(_coreConnectionString!);
                }
                catch
                {
                    _allSurveyItems = new List<SurveyItem>();
                }
                PopulateSurveys();

                if (_allAreaItems.Count == 0)
                {
                    txtStatus.Text = "AREAINF টেবিলে কোনো এলাকা পাওয়া যায়নি। ডেমো এলাকা ব্যবহার করা হচ্ছে।";
                    LoadFallbackAreaHierarchy();
                    return;
                }

                PopulateDivisions();
                txtStatus.Text = "প্রস্তুত: অনুগ্রহ করে বিভাগ, জেলা, উপজেলা এবং মৌজা নির্বাচন করে খুঁজুন বাটনে ক্লিক করুন।";
            }
            catch (Exception ex)
            {
                txtStatus.Text = "AREAINF লোড করার সময় ত্রুটি ঘটেছে: " + ex.Message;
                LoadFallbackAreaHierarchy();
            }
            finally
            {
                HideLoader();
            }
        }

        private void LoadFallbackAreaHierarchy()
        {
            _allAreaItems = new List<AreaHierarchyItem>
            {
                new AreaHierarchyItem { UnitCod = "010000000", UnitNam = "ঢাকা", UnitType = "বিভাগ" },
                new AreaHierarchyItem { UnitCod = "010500000", UnitNam = "ঢাকা", UnitType = "জেলা" },
                new AreaHierarchyItem { UnitCod = "010502000", UnitNam = "গুলশান / বাড্ডা", UnitType = "উপজেলা/থানা" },
                new AreaHierarchyItem { UnitCod = "010502003", UnitNam = "জোয়ার সাহারা", UnitType = "মৌজা", ResaNum = "81001" },
                new AreaHierarchyItem { UnitCod = "010502005", UnitNam = "ভাটারা", UnitType = "মৌজা", ResaNum = "81002" }
            };

            PopulateDivisions();
            PopulateSurveys();
        }

        private void PopulateSurveys()
        {
            var items = new List<SurveyItem>();
            if (_allSurveyItems != null && _allSurveyItems.Count > 0)
            {
                items.AddRange(_allSurveyItems);
            }
            else
            {
                items.Add(new SurveyItem { RsNum = "201801", RsName = "বিডিএস (BDS)" });
            }

            if (!items.Any(s => s.RsNum == "%"))
            {
                items.Add(new SurveyItem { RsNum = "%", RsName = "সব জরিপ / All Surveys" });
            }

            cmbSurvey.ItemsSource = items;
            SelectDefaultSurvey(items);
        }

        private void SelectDefaultSurvey(List<SurveyItem>? items = null)
        {
            var list = items ?? (cmbSurvey.ItemsSource as IEnumerable<SurveyItem>)?.ToList();
            if (list == null || list.Count == 0) return;

            var preferred = list.FirstOrDefault(s => s.RsNum == "201801") ?? list.First();
            cmbSurvey.SelectedItem = preferred;
        }

        /// <summary>
        /// 1. বিভাগ (Division): Strictly XX0000000 (XX != "00")
        /// </summary>
        private void PopulateDivisions()
        {
            _isPopulatingDropdowns = true;
            try
            {
                cmbDivision.ItemsSource = null;
                cmbDistrict.ItemsSource = null;
                cmbUpazila.ItemsSource = null;
                cmbMouza.ItemsSource = null;

                // বিভাগ: XX0000000
                var divisions = _allAreaItems.Where(a => a.IsDivision).OrderBy(a => a.UnitCod).ToList();

                if (divisions.Count == 0)
                {
                    // Synthesize divisions from distinct 2-digit prefixes if explicit XX0000000 row is missing
                    divisions = _allAreaItems
                        .Where(a => a.UnitCod.Length == 9 && a.DivisionCode != "00")
                        .GroupBy(a => a.DivisionCode)
                        .Select(g => new AreaHierarchyItem
                        {
                            UnitCod = g.Key + "0000000",
                            UnitNam = g.First(x => !string.IsNullOrWhiteSpace(x.UnitNam)).UnitNam
                        })
                        .OrderBy(a => a.UnitCod)
                        .ToList();
                }

                cmbDivision.ItemsSource = divisions;
                cmbDivision.DisplayMemberPath = nameof(AreaHierarchyItem.DisplayName);
                cmbDivision.SelectedValuePath = nameof(AreaHierarchyItem.DivisionCode);

                if (divisions.Count > 0)
                {
                    cmbDivision.SelectedIndex = 0;
                }
            }
            finally
            {
                _isPopulatingDropdowns = false;
            }

            CascadeDistricts();
        }

        private void CmbDivision_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isPopulatingDropdowns) return;
            CascadeDistricts();
        }

        /// <summary>
        /// 2. জেলা (District): Strictly XXXX00000 where Substring(2,2) != "00" (NEVER XX0000000)
        /// </summary>
        private void CascadeDistricts()
        {
            if (cmbDivision.SelectedItem is not AreaHierarchyItem selectedDiv) return;

            _isPopulatingDropdowns = true;
            try
            {
                string divCode = selectedDiv.DivisionCode;

                // জেলা: XXXX00000 strictly excluding XX0000000
                var districts = _allAreaItems
                    .Where(a => a.IsDistrict && a.DivisionCode == divCode)
                    .OrderBy(a => a.UnitCod)
                    .ToList();

                if (districts.Count == 0)
                {
                    districts = _allAreaItems
                        .Where(a => a.UnitCod.Length == 9 && a.DivisionCode == divCode && a.DistrictPart != "00")
                        .GroupBy(a => a.DistrictCode)
                        .Select(g => new AreaHierarchyItem
                        {
                            UnitCod = g.Key + "00000",
                            UnitNam = g.First(x => !string.IsNullOrWhiteSpace(x.UnitNam)).UnitNam
                        })
                        .OrderBy(a => a.UnitCod)
                        .ToList();
                }

                cmbDistrict.ItemsSource = districts;
                cmbDistrict.DisplayMemberPath = nameof(AreaHierarchyItem.DisplayName);
                cmbDistrict.SelectedValuePath = nameof(AreaHierarchyItem.DistrictCode);

                if (districts.Count > 0)
                {
                    cmbDistrict.SelectedIndex = 0;
                }
                else
                {
                    cmbDistrict.ItemsSource = null;
                }
            }
            finally
            {
                _isPopulatingDropdowns = false;
            }

            CascadeUpazilas();
        }

        private void CmbDistrict_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isPopulatingDropdowns) return;
            CascadeUpazilas();
        }

        /// <summary>
        /// 3. উপজেলা/থানা (Upazila): Strictly XXXXXX000 where Substring(4,2) != "00" (NEVER XXXX00000 or XX0000000)
        /// </summary>
        private void CascadeUpazilas()
        {
            if (cmbDistrict.SelectedItem is not AreaHierarchyItem selectedDist) return;

            _isPopulatingDropdowns = true;
            try
            {
                string distCode = selectedDist.DistrictCode;

                // উপজেলা/থানা: XXXXXX000 strictly excluding district and division
                var upazilas = _allAreaItems
                    .Where(a => a.IsUpazila && a.DistrictCode == distCode)
                    .OrderBy(a => a.UnitCod)
                    .ToList();

                if (upazilas.Count == 0)
                {
                    upazilas = _allAreaItems
                        .Where(a => a.UnitCod.Length == 9 && a.DistrictCode == distCode && a.UpazilaPart != "00")
                        .GroupBy(a => a.UpazilaCode)
                        .Select(g => new AreaHierarchyItem
                        {
                            UnitCod = g.Key + "000",
                            UnitNam = g.First(x => !string.IsNullOrWhiteSpace(x.UnitNam)).UnitNam
                        })
                        .OrderBy(a => a.UnitCod)
                        .ToList();
                }

                cmbUpazila.ItemsSource = upazilas;
                cmbUpazila.DisplayMemberPath = nameof(AreaHierarchyItem.DisplayName);
                cmbUpazila.SelectedValuePath = nameof(AreaHierarchyItem.UpazilaCode);

                if (upazilas.Count > 0)
                {
                    cmbUpazila.SelectedIndex = 0;
                }
                else
                {
                    cmbUpazila.ItemsSource = null;
                }
            }
            finally
            {
                _isPopulatingDropdowns = false;
            }

            CascadeMouzas();
        }

        private void CmbUpazila_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isPopulatingDropdowns) return;
            CascadeMouzas();
        }

        /// <summary>
        /// 4. মৌজা (Mouza): Strictly XXXXXXXXX where Substring(6,3) != "000" (NEVER parent levels)
        /// </summary>
        private void CascadeMouzas()
        {
            if (cmbUpazila.SelectedItem is not AreaHierarchyItem selectedUpazila) return;

            _isPopulatingDropdowns = true;
            try
            {
                string upazilaCode = selectedUpazila.UpazilaCode;

                // মৌজা: XXXXXXXXX strictly leaf nodes
                var mouzas = _allAreaItems
                    .Where(a => a.IsMouza && a.UpazilaCode == upazilaCode)
                    .OrderBy(a => a.UnitCod)
                    .ToList();

                cmbMouza.ItemsSource = mouzas;
                cmbMouza.DisplayMemberPath = nameof(AreaHierarchyItem.DisplayName);
                cmbMouza.SelectedValuePath = nameof(AreaHierarchyItem.UnitCod);

                if (mouzas.Count > 0)
                {
                    cmbMouza.SelectedIndex = 0;
                }
                else
                {
                    cmbMouza.ItemsSource = null;
                }
            }
            finally
            {
                _isPopulatingDropdowns = false;
            }

            UpdateActiveMouzaBadge();
        }

        private void CmbMouza_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isPopulatingDropdowns) return;
            UpdateActiveMouzaBadge();
        }

        private void UpdateActiveMouzaBadge()
        {
            if (cmbMouza.SelectedItem is AreaHierarchyItem mouza)
            {
                bdActiveMouzaBadge.Visibility = Visibility.Visible;
                txtActiveMouzaBadge.Text = $"মৌজা: {mouza.UnitNam}";
                txtStatus.Text = $"নির্বাচিত মৌজা: {mouza.UnitNam} — 'খুঁজুন' বাটনে ক্লিক করে রেকর্ড লোড করুন।";
            }
            else
            {
                bdActiveMouzaBadge.Visibility = Visibility.Collapsed;
            }
        }

        #endregion

        #region ================= SEARCH & DATA RETRIEVAL =================

        /// <summary>
        /// Executes the dedicated stored procedure [dbo_lis].[SP_LIS_GET_MIGRATED_RECORDS]
        /// against the core database for the selected Mouza, Survey, Khatian and Owner.
        /// </summary>
        private async void BtnSearch_Click(object sender, RoutedEventArgs e)
        {
            if (cmbMouza.SelectedItem is not AreaHierarchyItem selectedMouza)
            {
                ModernMessageBox.Show(
                    "অনুগ্রহ করে ড্রপডাউন থেকে একটি মৌজা নির্বাচন করুন।",
                    "মৌজা নির্বাচন আবশ্যক",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            if (string.IsNullOrWhiteSpace(_coreConnectionString))
            {
                ModernMessageBox.Show(
                    "ডাটাবেজ সংযোগ সক্রিয় নয়। অনুগ্রহ করে মূল উইন্ডো থেকে ডাটাবেজ সংযোগ নিশ্চিত করুন।",
                    "ডাটাবেজ সংযোগ অনুপস্থিত",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            string unitCod = selectedMouza.UnitCod;
            string rsNum = "201801";
            if (cmbSurvey.SelectedItem is SurveyItem selectedSurvey && !string.IsNullOrWhiteSpace(selectedSurvey.RsNum))
            {
                rsNum = selectedSurvey.RsNum;
            }
            else if (cmbSurvey.SelectedItem is ComboBoxItem cbi && cbi.Tag != null)
            {
                rsNum = cbi.Tag.ToString() ?? "201801";
            }

            // Normalize input so that search works with both Bangla and English digits
            string currentKhatianInput = txtCurrentKhatian.Text.Trim();
            string currentKhatian = BanglaNumberConverter.ToEnglishDigit(currentKhatianInput);
            string ownerName = txtOwner.Text.Trim();

            txtStatus.Text = $"[{selectedMouza.UnitNam}] এর রেকর্ডসমূহ ডাটাবেজ থেকে সংগ্রহ করা হচ্ছে...";
            ShowLoader(
                $"[{selectedMouza.UnitNam}] এর রেকর্ড অনুসন্ধান হচ্ছে...",
                "ডাটাবেজ থেকে খতিয়ান, মালিক ও দাগ ভিত্তিক ভূমি রেকর্ড সংগ্রহ করা হচ্ছে...");

            // Yield to UI dispatcher to immediately draw the loader and start animation before query execution
            await Task.Delay(50);

            try
            {
                _dsRecords = await LandRecordsViewerService.GetMigratedLandRecordsAsync(
                    _coreConnectionString,
                    "4103",
                    rsNum,
                    unitCod,
                    string.IsNullOrWhiteSpace(currentKhatian) ? null : currentKhatian,
                    string.IsNullOrWhiteSpace(ownerName) ? null : ownerName);
                _dsFixedRecords = null;
                _ownersByKhatianFixed = null;
                _plotsByKhatianFixed = null;
                RebuildRawKhatianIndexes();

                DataTable dtKhatians = (GetActiveDisplayDataSet() ?? _dsRecords).Tables["Khatians"];
                dgKhatians.ItemsSource = dtKhatians.DefaultView;
                txtKhatianCount.Text = $"{BanglaNumberConverter.ToBanglaDigit(dtKhatians.Rows.Count)}টি";
                PopulateFullscreenKhatianDropdown(dtKhatians);

                if (dtKhatians.Rows.Count > 0)
                {
                    dgKhatians.SelectedIndex = 0;
                    txtStatus.Text = $"অনুসন্ধান সম্পন্ন: {BanglaNumberConverter.ToBanglaDigit(dtKhatians.Rows.Count)}টি খতিয়ান লোড হয়েছে।";
                }
                else
                {
                    ClearPreview();
                    txtStatus.Text = "প্রদত্ত ফিল্টারের সাথে কোনো খতিয়ান মেলেনি। ফিল্টার পরিবর্তন করে পুনরায় চেষ্টা করুন।";
                }
            }
            catch (Exception ex)
            {
                txtStatus.Text = "ডাটা সংগ্রহের সময় ত্রুটি: " + ex.Message;
                ModernMessageBox.Show(
                    "রেকর্ড অনুসন্ধানের সময় ডাটাবেজে ত্রুটি হয়েছে:\n\n" + ex.Message +
                    "\n\nঅনুগ্রহ করে নিশ্চিত করুন [dbo_lis].[SP_LIS_GET_MIGRATED_RECORDS] ডাটাবেজে তৈরি করা আছে।",
                    "Database Query Error",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }
            finally
            {
                HideLoader();
            }
        }

        /// <summary>
        /// Synchronizes the single-page preview panel when a Khatian row is selected in the master list.
        /// </summary>
        private void DgKhatians_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (dgKhatians.SelectedItem is not DataRowView drv)
            {
                ClearPreview();
                SyncFullscreenSelectionFromGrid();
                return;
            }

            SyncFullscreenSelectionFromGrid();

            // Store selected row and mark both views dirty; render only the active tab immediately
            _pendingKhatianRow = drv;
            _isSoftwareViewDirty = true;
            _isKhatianViewDirty = true;

            if (rbKhatianView?.IsChecked == true)
            {
                RenderPendingKhatianView();
            }
            else
            {
                RenderPendingSoftwareView();
            }
        }

        private void RenderPendingSoftwareView()
        {
            if (_pendingKhatianRow is not DataRowView drv) return;
            _isSoftwareViewDirty = false;

            // Show preview content, hide empty state
            pnlEmptyPreview.Visibility = Visibility.Collapsed;
            pnlPreviewContent.Visibility = Visibility.Visible;

            string currentKhatian = drv["CurrentKhatian"]?.ToString() ?? string.Empty;
            string bnCurrentKhatian = BanglaNumberConverter.ToBanglaDigit(currentKhatian);
            string bnFormerKhatian = BanglaNumberConverter.ToBanglaDigit(drv["FormerKhatian"]);
            string bnEntryKhatian = BanglaNumberConverter.ToBanglaDigit(drv["EntryKhatian"]);
            string bnSheet = BanglaNumberConverter.ToBanglaDigit(drv["SheetNum"]);
            string mouzaName = drv["MouzaName"]?.ToString() ?? string.Empty;
            string rsNumVal = drv.DataView?.Table?.Columns.Contains("RsNum") == true ? (drv["RsNum"]?.ToString()?.Trim() ?? string.Empty) : string.Empty;
            string surveyName = drv["SurveyName"]?.ToString()?.Trim() ?? string.Empty;
            if ((string.IsNullOrWhiteSpace(surveyName) || surveyName == rsNumVal) && _allSurveyItems != null)
            {
                var matchedSurvey = _allSurveyItems.FirstOrDefault(s => string.Equals(s.RsNum?.Trim(), rsNumVal, StringComparison.OrdinalIgnoreCase));
                if (matchedSurvey != null && !string.IsNullOrWhiteSpace(matchedSurvey.RsName))
                {
                    surveyName = matchedSurvey.RsName;
                }
            }

            // Highlighted Banner and Hero Badge
            txtPrevHeroKhatianBadge.Text = $"খতিয়ান: {bnCurrentKhatian}";
            txtSelectedKhatianHeader.Text =
                $"🔍 খতিয়ান বিবরণী: খতিয়ান নং {bnCurrentKhatian} | মৌজা: {mouzaName} | জরিপ: {surveyName}";

            // Section 1: Identification & Overview Card
            txtPrevCurrentKhatian.Text = bnCurrentKhatian;
            txtPrevFormerKhatian.Text = !string.IsNullOrWhiteSpace(bnFormerKhatian) ? bnFormerKhatian : "—";
            txtPrevEntryKhatian.Text = !string.IsNullOrWhiteSpace(bnEntryKhatian) ? bnEntryKhatian : "—";
            txtPrevSheet.Text = !string.IsNullOrWhiteSpace(bnSheet) ? bnSheet : "—";
            txtPrevMouza.Text = mouzaName;
            txtPrevSurvey.Text = surveyName;
            txtPrevLandType.Text = drv["LandTypeName"]?.ToString() ?? "—";
            txtPrevPorchaTitle.Text = drv["PorchaTitle"]?.ToString() ?? "—";
            txtPrevTotalPlots.Text = $"{BanglaNumberConverter.ToBanglaDigit(drv["TotalPlots"])} টি";
            txtPrevTotalArea.Text = $"{BanglaNumberConverter.FormatBanglaDecimal(Convert.ToDecimal(drv["TotalArea"] ?? 0))} একর";
            txtPrevBadgeStatus.Text = drv["KhatianStatus"]?.ToString() ?? "খসড়া";
            txtPrevKhatianRemarks.Text = drv["KhatianRemarks"]?.ToString() ?? "—";

            // Section 2: Synchronize Owners Table (O(1) pre-indexed lookup)
            IReadOnlyList<DataRowView> ownerRows = GetOwnerRowsForKhatian(currentKhatian);
            dgOwners.ItemsSource = ownerRows;
            txtOwnerCount.Text = $"মালিক সংখ্যা: {BanglaNumberConverter.ToBanglaDigit(ownerRows.Count)} জন";

            // Section 3: Synchronize Plots Table (O(1) pre-indexed lookup)
            IReadOnlyList<DataRowView> plotRows = GetPlotRowsForKhatian(currentKhatian);
            dgPlots.ItemsSource = plotRows;
            txtPlotCount.Text = $"দাগ সংখ্যা: {BanglaNumberConverter.ToBanglaDigit(plotRows.Count)}টি";

            // Section 4: System Audit & Metadata Card (ADMIN ONLY)
            if (UserSession.IsAdmin)
            {
                cardAuditSection.Visibility = Visibility.Visible;
                txtAuditUserId.Text = drv["EntryUserId"]?.ToString() ?? "—";

                string sealId = BanglaNumberConverter.ToBanglaDigit(drv["SealId"]);
                string sealDesc = drv["SealDesc"]?.ToString() ?? "";
                txtAuditSeal.Text = !string.IsNullOrWhiteSpace(sealDesc)
                    ? $"{sealId} - {sealDesc}"
                    : (!string.IsNullOrWhiteSpace(sealId) ? sealId : "—");

                txtAuditTerminal.Text = drv["TerminalId"]?.ToString() ?? "—";
                txtAuditTime.Text = BanglaNumberConverter.ToBanglaDigit(drv["EntryTime"]?.ToString() ?? "—");
                txtAuditNote.Text = drv["KhatianNote"]?.ToString() ?? "—";
                txtAuditRemarks.Text = drv["KhatianRemarks"]?.ToString() ?? "—";
            }
            else
            {
                cardAuditSection.Visibility = Visibility.Collapsed;
            }
        }

        private void RenderPendingKhatianView()
        {
            if (_pendingKhatianRow is not DataRowView drv) return;
            _isKhatianViewDirty = false;

            string currentKhatian = drv["CurrentKhatian"]?.ToString() ?? string.Empty;
            IReadOnlyList<DataRowView> ownerRows = GetOwnerRowsForKhatian(currentKhatian);
            IReadOnlyList<DataRowView> plotRows = GetPlotRowsForKhatian(currentKhatian);

            pnlKhatianEmpty.Visibility = Visibility.Collapsed;
            svKhatianDoc.Visibility = Visibility.Visible;
            RenderKhatianReportView(drv, ownerRows, plotRows);
        }

        private void ClearPreview()
        {
            _pendingKhatianRow = null;
            _isSoftwareViewDirty = false;
            _isKhatianViewDirty = false;
            pnlEmptyPreview.Visibility = Visibility.Visible;
            pnlPreviewContent.Visibility = Visibility.Collapsed;

            dgOwners.ItemsSource = null;
            dgPlots.ItemsSource = null;
            txtOwnerCount.Text = "মালিক সংখ্যা: ০ জন";
            txtPlotCount.Text = "দাগ সংখ্যা: ০টি";

            txtPrevHeroKhatianBadge.Text = "খতিয়ান: —";
            txtSelectedKhatianHeader.Text = "🔍 নির্বাচিত খতিয়ানের পূর্ণাঙ্গ বিবরণী (Preview)";

            txtPrevCurrentKhatian.Text = "—";
            txtPrevFormerKhatian.Text = "—";
            txtPrevEntryKhatian.Text = "—";
            txtPrevSheet.Text = "—";
            txtPrevMouza.Text = "—";
            txtPrevSurvey.Text = "—";
            txtPrevLandType.Text = "—";
            txtPrevPorchaTitle.Text = "—";
            txtPrevTotalPlots.Text = "০ টি";
            txtPrevTotalArea.Text = "০.০০০০ একর";
            txtPrevBadgeStatus.Text = "—";
            txtPrevKhatianRemarks.Text = "—";

            txtAuditNote.Text = "—";
            txtAuditRemarks.Text = "—";
            txtAuditUserId.Text = "—";
            txtAuditSeal.Text = "—";
            txtAuditTerminal.Text = "—";
            txtAuditTime.Text = "—";

            cardAuditSection.Visibility = UserSession.IsAdmin ? Visibility.Visible : Visibility.Collapsed;

            // Clear Khatian View
            pnlKhatianEmpty.Visibility = Visibility.Visible;
            svKhatianDoc.Visibility = Visibility.Collapsed;
            icKhatianRows.ItemsSource = null;
            txtKhatianViewHeroBadge.Text = "খতিয়ান: —";
            rptKhatianNo.Text = "—";
            rptFormerKhatianNo.Text = "—";
            rptTotalOwnerShare.Text = "—";
            rptTotalPlotAcre.Text = "—";
            rptTotalPlotAjutangsho.Text = "—";
            rptTotalKhatianAcre.Text = "—";
            rptTotalKhatianAjutangsho.Text = "—";
        }

        /// <summary>
        /// Clears all input search filters and resets selection.
        /// </summary>
        private void BtnReset_Click(object sender, RoutedEventArgs e)
        {
            txtCurrentKhatian.Text = string.Empty;
            txtOwner.Text = string.Empty;
            SelectDefaultSurvey();

            if (cmbDivision.Items.Count > 0)
            {
                cmbDivision.SelectedIndex = 0;
            }

            dgKhatians.ItemsSource = null;
            cmbFsKhatianList.ItemsSource = null;
            UpdateFullscreenNavState();
            txtKhatianCount.Text = "০টি";
            ClearPreview();

            txtStatus.Text = "ফিল্টার রিসেট করা হয়েছে। অনুগ্রহ করে নতুন করে অনুসন্ধান করুন।";
        }

        #endregion

        #region ================= CSV EXPORTS (UTF-8 BOM) =================

        /// <summary>
        /// Exports the Khatians master list to CSV with UTF-8 BOM encoding.
        /// </summary>
        private void BtnExportKhatiansCsv_Click(object sender, RoutedEventArgs e)
        {
            if (!UserSession.IsAdmin)
            {
                ModernMessageBox.Show("শুধুমাত্র অ্যাডমিন ব্যবহারকারীদের জন্য এই সুবিধাটি অনুমোদিত।", "অনুমতি সীমাবদ্ধ", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (_dsRecords == null || !_dsRecords.Tables.Contains("Khatians") || _dsRecords.Tables["Khatians"].Rows.Count == 0)
            {
                ModernMessageBox.Show("এক্সপোর্ট করার মতো কোনো খতিয়ান ডাটা নেই।", "তথ্য নেই", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var sfd = new SaveFileDialog
            {
                Title = "খতিয়ান তালিকা এক্সপোর্ট করুন (CSV)",
                Filter = "CSV File (*.csv)|*.csv",
                FileName = $"Khatians_Export_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
            };

            if (sfd.ShowDialog() != true) return;

            try
            {
                var sb = new StringBuilder();
                DataTable dt = _dsRecords.Tables["Khatians"];

                // Header
                var colHeaders = new List<string>();
                foreach (DataColumn col in dt.Columns)
                {
                    colHeaders.Add($"\"{col.ColumnName}\"");
                }
                sb.AppendLine(string.Join(",", colHeaders));

                // Rows
                foreach (DataRow row in dt.Rows)
                {
                    var fields = new List<string>();
                    foreach (DataColumn col in dt.Columns)
                    {
                        string val = row[col]?.ToString() ?? "";
                        fields.Add($"\"{val.Replace("\"", "\"\"")}\"");
                    }
                    sb.AppendLine(string.Join(",", fields));
                }

                // Write with UTF-8 BOM for proper Bengali rendering in Excel
                File.WriteAllText(sfd.FileName, sb.ToString(), new UTF8Encoding(true));

                ModernMessageBox.Show(
                    $"খতিয়ান তালিকা সফলভাবে এক্সপোর্ট করা হয়েছে:\n\n{sfd.FileName}",
                    "এক্সপোর্ট সম্পন্ন",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show("CSV এক্সপোর্টে ত্রুটি: " + ex.Message, "Export Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        /// <summary>
        /// Exports complete detailed records (Khatian + Owners + Plots) to CSV.
        /// </summary>
        private void BtnExportDetailsCsv_Click(object sender, RoutedEventArgs e)
        {
            if (!UserSession.IsAdmin)
            {
                ModernMessageBox.Show("শুধুমাত্র অ্যাডমিন ব্যবহারকারীদের জন্য এই সুবিধাটি অনুমোদিত।", "অনুমতি সীমাবদ্ধ", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (_dsRecords == null || !_dsRecords.Tables.Contains("Khatians") || _dsRecords.Tables["Khatians"].Rows.Count == 0)
            {
                ModernMessageBox.Show("এক্সপোর্ট করার মতো কোনো বিস্তারিত ডাটা নেই।", "তথ্য নেই", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var sfd = new SaveFileDialog
            {
                Title = "সম্পূর্ণ বিস্তারিত রেকর্ড এক্সপোর্ট করুন (CSV)",
                Filter = "CSV File (*.csv)|*.csv",
                FileName = $"LandRecords_FullDetail_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
            };

            if (sfd.ShowDialog() != true) return;

            try
            {
                var sb = new StringBuilder();

                // Detailed Combined Headers
                sb.AppendLine("SlNo,CurrentKhatian,FormerKhatian,MouzaName,SurveyName,SheetNum,LandTypeName,PorchaTitle,OwnerSerial,OwnerName,FatherName,MotherName,SpouseName,Nid,BirthReg,Mobile,OwnerAddress,OwnerShareArea,PlotSerial,CurrentPlot,FormerPlot,CsPlot,AgriLandClass_4Ka,NonAgriLandClass_4Kha,LocalName_4Ga,TotalPlotArea,KhatianShare,KhatianPlotArea,PlotRemarks");

                DataTable dtKht = _dsRecords.Tables["Khatians"];
                DataTable? dtOwners = _dsRecords.Tables.Contains("Owners") ? _dsRecords.Tables["Owners"] : null;
                DataTable? dtPlots = _dsRecords.Tables.Contains("Plots") ? _dsRecords.Tables["Plots"] : null;

                int rowCount = 0;
                foreach (DataRow khtRow in dtKht.Rows)
                {
                    string khtNum = khtRow["CurrentKhatian"]?.ToString() ?? "";
                    var ownerRows = dtOwners?.Select($"CurrentKhatian = '{khtNum.Replace("'", "''")}'") ?? Array.Empty<DataRow>();
                    var plotRows = dtPlots?.Select($"CurrentKhatian = '{khtNum.Replace("'", "''")}'") ?? Array.Empty<DataRow>();

                    int maxRows = Math.Max(ownerRows.Length, plotRows.Length);
                    if (maxRows == 0) maxRows = 1;

                    for (int i = 0; i < maxRows; i++)
                    {
                        rowCount++;
                        var oRow = i < ownerRows.Length ? ownerRows[i] : null;
                        var pRow = i < plotRows.Length ? plotRows[i] : null;

                        var fields = new List<string>
                        {
                            rowCount.ToString(),
                            CsvEscape(khtRow["CurrentKhatian"]),
                            CsvEscape(khtRow["FormerKhatian"]),
                            CsvEscape(khtRow["MouzaName"]),
                            CsvEscape(khtRow["SurveyName"]),
                            CsvEscape(khtRow["SheetNum"]),
                            CsvEscape(khtRow["LandTypeName"]),
                            CsvEscape(khtRow["PorchaTitle"]),
                            CsvEscape(oRow?["OwnerSerial"]),
                            CsvEscape(oRow?["OwnerName"]),
                            CsvEscape(oRow?["FatherName"]),
                            CsvEscape(oRow?["MotherName"]),
                            CsvEscape(oRow?["SpouseName"]),
                            CsvEscape(oRow?["Nid"]),
                            CsvEscape(oRow?["BirthReg"]),
                            CsvEscape(oRow?["Phone"]),
                            CsvEscape(oRow?["Address"]),
                            CsvEscape(oRow?["OwnerShareArea"]),
                            CsvEscape(pRow?["PlotSerial"]),
                            CsvEscape(pRow?["CurrentPlot"]),
                            CsvEscape(pRow?["FormerPlot"]),
                            CsvEscape(pRow?["CsPlot"]),
                            CsvEscape(pRow?["AgriLandClass_4Ka"]),
                            CsvEscape(pRow?["NonAgriLandClass_4Kha"]),
                            CsvEscape(pRow?["LocalName_4Ga"]),
                            CsvEscape(pRow?["TotalPlotArea"]),
                            CsvEscape(pRow?["KhatianShare"]),
                            CsvEscape(pRow?["KhatianPlotArea"]),
                            CsvEscape(pRow?["PlotRemarks"])
                        };

                        sb.AppendLine(string.Join(",", fields));
                    }
                }

                File.WriteAllText(sfd.FileName, sb.ToString(), new UTF8Encoding(true));

                ModernMessageBox.Show(
                    $"সম্পূর্ণ বিস্তারিত রেকর্ড সফলভাবে এক্সপোর্ট করা হয়েছে ({rowCount} সারি):\n\n{sfd.FileName}",
                    "এক্সপোর্ট সম্পন্ন",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                ModernMessageBox.Show("CSV এক্সপোর্টে ত্রুটি: " + ex.Message, "Export Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private static string CsvEscape(object? obj)
        {
            if (obj == null || obj == DBNull.Value) return "\"\"";
            string s = obj.ToString() ?? "";
            return $"\"{s.Replace("\"", "\"\"")}\"";
        }

        #endregion

        #region ================= ROLE PERMISSIONS & VIEW SWITCHER =================

        /// <summary>
        /// Applies role-based access control:
        ///   - Normal users can ONLY view reports (Software View & Khatian View), search, zoom, and close.
        ///   - Normal users have CSV exports, admin print, and audit trails completely hidden.
        /// </summary>
        private bool IsFixedPreviewActive => UserSession.IsAdmin && (tglFixedPreview?.IsChecked == true);

        private string FormatPreviewText(string? value) =>
            IsFixedPreviewActive ? BanglaDisplaySanitizer.FixForPreview(value) : (value ?? string.Empty);

        private DataSet? GetActiveDisplayDataSet()
        {
            if (_dsRecords == null) return null;
            if (!IsFixedPreviewActive) return _dsRecords;
            if (_dsFixedRecords != null) return _dsFixedRecords;

            DataSet copy = _dsRecords.Copy();
            var keyColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "CurrentKhatian", "RsNum", "UnitCod", "EntryUserId", "SealId"
            };

            foreach (DataTable table in copy.Tables)
            {
                var textCols = new List<DataColumn>();
                foreach (DataColumn col in table.Columns)
                {
                    if (col.DataType == typeof(string) && !keyColumns.Contains(col.ColumnName))
                        textCols.Add(col);
                }

                if (textCols.Count == 0) continue;

                foreach (DataRow row in table.Rows)
                {
                    foreach (DataColumn col in textCols)
                    {
                        if (!row.IsNull(col))
                        {
                            string? raw = row[col]?.ToString();
                            if (!string.IsNullOrEmpty(raw))
                                row[col] = BanglaDisplaySanitizer.FixForPreview(raw);
                        }
                    }
                }
            }

            _dsFixedRecords = copy;
            _ownersByKhatianFixed = copy.Tables.Contains("Owners") ? BuildKhatianIndex(copy.Tables["Owners"]) : new Dictionary<string, List<DataRowView>>(StringComparer.Ordinal);
            _plotsByKhatianFixed = copy.Tables.Contains("Plots") ? BuildKhatianIndex(copy.Tables["Plots"]) : new Dictionary<string, List<DataRowView>>(StringComparer.Ordinal);
            return _dsFixedRecords;
        }

        private void RebuildRawKhatianIndexes()
        {
            _ownersByKhatianRaw = (_dsRecords != null && _dsRecords.Tables.Contains("Owners"))
                ? BuildKhatianIndex(_dsRecords.Tables["Owners"])
                : new Dictionary<string, List<DataRowView>>(StringComparer.Ordinal);

            _plotsByKhatianRaw = (_dsRecords != null && _dsRecords.Tables.Contains("Plots"))
                ? BuildKhatianIndex(_dsRecords.Tables["Plots"])
                : new Dictionary<string, List<DataRowView>>(StringComparer.Ordinal);
        }

        private static Dictionary<string, List<DataRowView>> BuildKhatianIndex(DataTable table)
        {
            var index = new Dictionary<string, List<DataRowView>>(StringComparer.Ordinal);
            DataView dv = table.DefaultView;
            for (int i = 0; i < dv.Count; i++)
            {
                DataRowView row = dv[i];
                string key = row["CurrentKhatian"]?.ToString() ?? string.Empty;
                if (!index.TryGetValue(key, out List<DataRowView>? list))
                {
                    list = new List<DataRowView>(4);
                    index[key] = list;
                }
                list.Add(row);
            }
            return index;
        }

        private IReadOnlyList<DataRowView> GetOwnerRowsForKhatian(string currentKhatian)
        {
            if (IsFixedPreviewActive)
            {
                GetActiveDisplayDataSet();
                if (_ownersByKhatianFixed != null && _ownersByKhatianFixed.TryGetValue(currentKhatian, out var fixedList))
                    return fixedList;
                return Array.Empty<DataRowView>();
            }

            return _ownersByKhatianRaw.TryGetValue(currentKhatian, out var rawList)
                ? rawList
                : Array.Empty<DataRowView>();
        }

        private IReadOnlyList<DataRowView> GetPlotRowsForKhatian(string currentKhatian)
        {
            if (IsFixedPreviewActive)
            {
                GetActiveDisplayDataSet();
                if (_plotsByKhatianFixed != null && _plotsByKhatianFixed.TryGetValue(currentKhatian, out var fixedList))
                    return fixedList;
                return Array.Empty<DataRowView>();
            }

            return _plotsByKhatianRaw.TryGetValue(currentKhatian, out var rawList)
                ? rawList
                : Array.Empty<DataRowView>();
        }

        private void TglFixedPreview_Changed(object sender, RoutedEventArgs e)
        {
            if (!IsLoaded) return;

            if (!UserSession.IsAdmin)
            {
                if (tglFixedPreview != null) tglFixedPreview.IsChecked = false;
                return;
            }

            DataSet? displayDs = GetActiveDisplayDataSet();
            if (displayDs == null || !displayDs.Tables.Contains("Khatians"))
                return;

            string? selectedKhatian = (dgKhatians.SelectedItem as DataRowView)?["CurrentKhatian"]?.ToString();

            DataTable dtKhatians = displayDs.Tables["Khatians"];
            dgKhatians.ItemsSource = dtKhatians.DefaultView;
            PopulateFullscreenKhatianDropdown(dtKhatians);

            if (dtKhatians.Rows.Count > 0)
            {
                int targetIndex = 0;
                if (!string.IsNullOrEmpty(selectedKhatian))
                {
                    for (int i = 0; i < dgKhatians.Items.Count; i++)
                    {
                        if (dgKhatians.Items[i] is DataRowView row &&
                            string.Equals(row["CurrentKhatian"]?.ToString(), selectedKhatian, StringComparison.Ordinal))
                        {
                            targetIndex = i;
                            break;
                        }
                    }
                }

                dgKhatians.SelectedIndex = targetIndex;
                dgKhatians.ScrollIntoView(dgKhatians.SelectedItem);
            }

            txtStatus.Text = IsFixedPreviewActive
                ? "✨ Fixed Preview চালু হয়েছে (ডিসপ্লে প্রিভিউ — ডাটাবেজ অপরিবর্তিত)।"
                : "ডাটাবেজের মূল (Raw) প্রিভিউ দেখানো হচ্ছে।";
        }

        private void ApplyUserRolePermissions()
        {
            bool isAdmin = UserSession.IsAdmin;
            btnExportKhatiansCsv.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
            btnExportDetailsCsv.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
            cardAuditSection.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
            tglFixedPreview.Visibility = isAdmin ? Visibility.Visible : Visibility.Collapsed;
            tglFixedPreview.IsChecked = false;
        }

        /// <summary>
        /// Handles switching between '💻 সফটওয়্যার ভিউ' and '📜 খতিয়ান ভিউ (পর্চা)'.
        /// </summary>
        private void ViewTab_Checked(object sender, RoutedEventArgs e)
        {
            if (pnlSoftwareView == null || pnlKhatianView == null) return;

            if (rbSoftwareView?.IsChecked == true)
            {
                pnlSoftwareView.Visibility = Visibility.Visible;
                pnlKhatianView.Visibility = Visibility.Collapsed;
                if (_isSoftwareViewDirty && _pendingKhatianRow != null)
                    RenderPendingSoftwareView();
            }
            else if (rbKhatianView?.IsChecked == true)
            {
                pnlSoftwareView.Visibility = Visibility.Collapsed;
                pnlKhatianView.Visibility = Visibility.Visible;
                if (_isKhatianViewDirty && _pendingKhatianRow != null)
                    RenderPendingKhatianView();
                Dispatcher.BeginInvoke(new Action(FitKhatianToWidth), System.Windows.Threading.DispatcherPriority.Loaded);
            }
        }

        #endregion

        #region ================= KHATIAN VIEW (FORM 5462) RENDERING & ZOOM =================

        private void FitKhatianToWidth()
        {
            if (svKhatianDoc == null) return;
            double availableWidth = svKhatianDoc.ActualWidth - 52;
            if (availableWidth > 300)
            {
                double targetZoom = Math.Clamp(Math.Round(availableWidth / 1122.0, 2), 0.5, 2.5);
                SetZoom(targetZoom);
            }
        }

        private void BtnZoomFitWidth_Click(object sender, RoutedEventArgs e)
        {
            FitKhatianToWidth();
        }

        private void SetZoom(double zoom)
        {
            zoom = Math.Clamp(zoom, 0.5, 2.5);
            if (stKhatianZoom != null)
            {
                stKhatianZoom.ScaleX = zoom;
                stKhatianZoom.ScaleY = zoom;
            }
            if (txtKhatianZoomLevel != null)
            {
                txtKhatianZoomLevel.Text = BanglaNumberConverter.ToBanglaDigit($"{(int)Math.Round(zoom * 100)}%");
            }
            if (txtFsZoomLevel != null)
            {
                txtFsZoomLevel.Text = BanglaNumberConverter.ToBanglaDigit($"{(int)Math.Round(zoom * 100)}%");
            }
            if (slKhatianZoom != null && Math.Abs(slKhatianZoom.Value - zoom) > 0.01)
            {
                slKhatianZoom.Value = zoom;
            }
        }

        private void BtnZoomIn_Click(object sender, RoutedEventArgs e)
        {
            SetZoom((stKhatianZoom?.ScaleX ?? 1.0) + 0.1);
        }

        private void BtnZoomOut_Click(object sender, RoutedEventArgs e)
        {
            SetZoom((stKhatianZoom?.ScaleX ?? 1.0) - 0.1);
        }

        private void BtnZoomReset_Click(object sender, RoutedEventArgs e)
        {
            SetZoom(1.0);
        }

        private void SlKhatianZoom_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            SetZoom(e.NewValue);
        }

        private void SvKhatianDoc_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                e.Handled = true;
                double currentZoom = stKhatianZoom?.ScaleX ?? 1.0;
                double delta = e.Delta > 0 ? 0.1 : -0.1;
                SetZoom(currentZoom + delta);
            }
        }


        private static void SplitAcreAndAjutangsho(object? areaObj, out string acreStr, out string ajuStr)
        {
            acreStr = "০";
            ajuStr = "০০০০";
            if (areaObj == null || areaObj == DBNull.Value) return;

            string s = areaObj.ToString()?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(s)) return;

            if (decimal.TryParse(s, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out decimal val) ||
                decimal.TryParse(s, out val))
            {
                long acre = (long)Math.Truncate(val);
                decimal remainder = Math.Abs(val - acre);
                long ajutangsho = (long)Math.Round(remainder * 10000m);
                acreStr = BanglaNumberConverter.ToBanglaDigit(acre.ToString());
                ajuStr = BanglaNumberConverter.ToBanglaDigit(ajutangsho.ToString("D4"));
            }
        }

        /// <summary>
        /// Renders the official Form 5462 Bangladesh Khatian (Porcha) layout
        /// strictly following DevResource\KhotiyanPdf.pdf specifications.
        /// </summary>
        private void RenderKhatianReportView(DataRowView drv, IReadOnlyList<DataRowView>? dvOwners, IReadOnlyList<DataRowView>? dvPlots)
        {
            string currentKhatian = drv["CurrentKhatian"]?.ToString() ?? string.Empty;
            string bnCurrentKhatian = BanglaNumberConverter.ToBanglaDigit(currentKhatian);
            string bnFormerKhatian = BanglaNumberConverter.ToBanglaDigit(drv["FormerKhatian"]);
            string mouzaName = drv["MouzaName"]?.ToString() ?? string.Empty;
            string rsNumVal = drv.DataView?.Table?.Columns.Contains("RsNum") == true ? (drv["RsNum"]?.ToString()?.Trim() ?? string.Empty) : string.Empty;
            string surveyName = drv["SurveyName"]?.ToString()?.Trim() ?? string.Empty;
            if ((string.IsNullOrWhiteSpace(surveyName) || surveyName == rsNumVal) && _allSurveyItems != null)
            {
                var matchedSurvey = _allSurveyItems.FirstOrDefault(s => string.Equals(s.RsNum?.Trim(), rsNumVal, StringComparison.OrdinalIgnoreCase));
                if (matchedSurvey != null && !string.IsNullOrWhiteSpace(matchedSurvey.RsName))
                {
                    surveyName = matchedSurvey.RsName;
                }
            }
            string khatianStatus = drv["KhatianStatus"]?.ToString()?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(khatianStatus))
            {
                khatianStatus = "বুঝারত স্তর";
            }

            // Badges & Headers
            txtKhatianViewHeroBadge.Text = $"খতিয়ান: {bnCurrentKhatian}";
            rptKhatianNo.Text = bnCurrentKhatian;
            rptFormerKhatianNo.Text = !string.IsNullOrWhiteSpace(bnFormerKhatian) ? bnFormerKhatian : "—";
            rptSurveyName.Text = !string.IsNullOrWhiteSpace(surveyName) ? surveyName : "বি. এস.";
            rptMouza.Text = !string.IsNullOrWhiteSpace(mouzaName) ? mouzaName : "—";

            // Status Badge & Diagonal Watermark
            rptKhatianStatusPill.Text = $"{khatianStatus} -এর এন্ট্রি চলমান";
            txtKhatianWatermark.Text = $"{khatianStatus} চলমান";

            // Administrative Hierarchy
            if (cmbDivision.SelectedItem is AreaHierarchyItem divItem && !string.IsNullOrWhiteSpace(divItem.UnitNam))
                rptDivision.Text = FormatPreviewText(divItem.UnitNam);
            else
                rptDivision.Text = "—";

            if (cmbDistrict.SelectedItem is AreaHierarchyItem distItem && !string.IsNullOrWhiteSpace(distItem.UnitNam))
                rptDistrict.Text = FormatPreviewText(distItem.UnitNam);
            else
                rptDistrict.Text = "—";

            if (cmbUpazila.SelectedItem is AreaHierarchyItem upaItem && !string.IsNullOrWhiteSpace(upaItem.UnitNam))
                rptUpazila.Text = FormatPreviewText(upaItem.UnitNam);
            else
                rptUpazila.Text = "—";

            string mouzaUnitCod = string.Empty;
            if (cmbMouza.SelectedItem is AreaHierarchyItem mouzaItem)
            {
                if (!string.IsNullOrWhiteSpace(mouzaItem.UnitNam))
                    rptMouza.Text = FormatPreviewText(mouzaItem.UnitNam);
                if (!string.IsNullOrWhiteSpace(mouzaItem.UnitCod))
                    mouzaUnitCod = mouzaItem.UnitCod.Trim();
            }
            if (string.IsNullOrWhiteSpace(mouzaUnitCod) && drv.DataView?.Table?.Columns.Contains("UnitCod") == true)
            {
                mouzaUnitCod = drv["UnitCod"]?.ToString()?.Trim() ?? string.Empty;
            }
            if (mouzaUnitCod.Length >= 3)
            {
                string lastThree = mouzaUnitCod.Substring(mouzaUnitCod.Length - 3);
                rptJLNo.Text = BanglaNumberConverter.ToBanglaDigit(lastThree);
            }
            else if (!string.IsNullOrWhiteSpace(mouzaUnitCod))
            {
                rptJLNo.Text = BanglaNumberConverter.ToBanglaDigit(mouzaUnitCod);
            }
            else
            {
                rptJLNo.Text = "—";
            }

            // Generate scannable QR code once per Mouza code
            RenderKhatianQrCode(mouzaUnitCod);

            string rawSheet = drv["SheetNum"]?.ToString()?.Trim() ?? string.Empty;
            if (int.TryParse(rawSheet, out int sheetInt))
                rptSheetNo.Text = BanglaNumberConverter.ToBanglaDigit(sheetInt.ToString("D3"));
            else if (!string.IsNullOrWhiteSpace(rawSheet))
                rptSheetNo.Text = BanglaNumberConverter.ToBanglaDigit(rawSheet);
            else
                rptSheetNo.Text = "০০১";

            // Build Form 5462 Rows (aligning Owners Col 1-2 with Plots Col 3-8 side-by-side)
            int ownerCount = dvOwners != null ? dvOwners.Count : 0;
            int plotCount = dvPlots != null ? dvPlots.Count : 0;
            int maxRows = Math.Max(ownerCount, plotCount);
            if (maxRows == 0) maxRows = 1;

            var reportRows = new List<KhatianReportRow>();
            decimal sumOwnerShare = 0m;
            decimal sumTotalPlotArea = 0m;
            decimal sumKhatianPlotArea = 0m;

            for (int i = 0; i < maxRows; i++)
            {
                var row = new KhatianReportRow();

                // Owner Info (Col 0 & 1)
                if (dvOwners != null && i < ownerCount)
                {
                    var oRow = dvOwners[i];
                    string oName = oRow["OwnerName"]?.ToString() ?? string.Empty;
                    string fName = oRow["FatherName"]?.ToString() ?? string.Empty;
                    string mName = oRow["MotherName"]?.ToString() ?? string.Empty;
                    string spName = oRow["SpouseName"]?.ToString() ?? string.Empty;
                    string addr = oRow["Address"]?.ToString() ?? string.Empty;
                    string nid = oRow["Nid"]?.ToString() ?? string.Empty;
                    string br = oRow["BirthReg"]?.ToString() ?? string.Empty;

                    var sbOwner = new StringBuilder();
                    if (i == 0)
                    {
                        string landTypeName = drv.DataView?.Table?.Columns.Contains("LandTypeName") == true
                            ? (drv["LandTypeName"]?.ToString()?.Trim() ?? string.Empty)
                            : string.Empty;

                        if (!string.IsNullOrWhiteSpace(landTypeName))
                        {
                            sbOwner.AppendLine(landTypeName);
                        }
                        else
                        {
                            string grp = oRow["OwnerGroup"]?.ToString()?.Trim() ?? string.Empty;
                            if (grp == "2" || grp == "০২" || grp == "খাস")
                                sbOwner.AppendLine("সরকারি মালিক");
                            else
                                sbOwner.AppendLine("বেসরকারি মালিক");
                        }
                    }

                    string bnSerial = BanglaNumberConverter.ToBanglaDigit((i + 1).ToString());
                    sbOwner.Append($"({bnSerial}) {oName}");

                    if (!string.IsNullOrWhiteSpace(nid))
                        sbOwner.Append($"\nজা.প.নং-{BanglaNumberConverter.ToBanglaDigit(nid)}");
                    else if (!string.IsNullOrWhiteSpace(br))
                        sbOwner.Append($"\nজ.নি.নং-{BanglaNumberConverter.ToBanglaDigit(br)}");

                    if (!string.IsNullOrWhiteSpace(fName))
                        sbOwner.Append($"\nপিতা: {fName}");
                    if (!string.IsNullOrWhiteSpace(mName))
                        sbOwner.Append($"\nমাতা: {mName}");
                    if (!string.IsNullOrWhiteSpace(spName))
                        sbOwner.Append($"\nস্বামী/স্ত্রী: {spName}");
                    if (!string.IsNullOrWhiteSpace(addr))
                        sbOwner.Append($"\nঠিকানা: {addr}");

                    row.OwnerDetails = sbOwner.ToString();

                    if (decimal.TryParse(oRow["OwnerShareArea"]?.ToString(), out decimal shareVal))
                    {
                        row.OwnerShare = BanglaNumberConverter.FormatBanglaDecimal(shareVal, "0.000");
                        sumOwnerShare += shareVal;
                    }
                    else
                    {
                        row.OwnerShare = "০.০০০";
                    }
                }

                // Plot Info (Col 2 to 12)
                if (dvPlots != null && i < plotCount)
                {
                    var pRow = dvPlots[i];
                    row.FormerPlot = BanglaNumberConverter.ToBanglaDigit(pRow["FormerPlot"]);
                    row.CurrentPlot = BanglaNumberConverter.ToBanglaDigit(pRow["CurrentPlot"]);
                    row.AgriClass_4Ka = pRow["AgriLandClass_4Ka"]?.ToString() ?? string.Empty;
                    row.NonAgriClass_4Kha = pRow["NonAgriLandClass_4Kha"]?.ToString() ?? string.Empty;
                    row.LocalName_4Ga = pRow["LocalName_4Ga"]?.ToString() ?? string.Empty;

                    SplitAcreAndAjutangsho(pRow["TotalPlotArea"], out string tAcre, out string tAju);
                    row.TotalPlotAcre = tAcre;
                    row.TotalPlotAjutangsho = tAju;
                    if (decimal.TryParse(pRow["TotalPlotArea"]?.ToString(), out decimal tAreaVal))
                        sumTotalPlotArea += tAreaVal;

                    if (decimal.TryParse(pRow["KhatianShare"]?.ToString(), out decimal kShareVal))
                        row.KhatianShare = BanglaNumberConverter.FormatBanglaDecimal(kShareVal, "0.000");
                    else
                        row.KhatianShare = "০.০০০";

                    SplitAcreAndAjutangsho(pRow["KhatianPlotArea"], out string kAcre, out string kAju);
                    row.KhatianPlotAcre = kAcre;
                    row.KhatianPlotAjutangsho = kAju;
                    if (decimal.TryParse(pRow["KhatianPlotArea"]?.ToString(), out decimal kAreaVal))
                        sumKhatianPlotArea += kAreaVal;

                    row.Remarks = pRow["PlotRemarks"]?.ToString() ?? string.Empty;
                }

                reportRows.Add(row);
            }

            icKhatianRows.ItemsSource = reportRows;
            _currentKhatianReportRows = reportRows;

            // Totals Row (DevResource\KhotiyanPdf.pdf format)
            rptTotalOwnerShare.Text = BanglaNumberConverter.FormatBanglaDecimal(sumOwnerShare, "0.000");
            SplitAcreAndAjutangsho(sumTotalPlotArea, out string totPltAcre, out string totPltAju);
            rptTotalPlotAcre.Text = totPltAcre;
            rptTotalPlotAjutangsho.Text = totPltAju;

            SplitAcreAndAjutangsho(sumKhatianPlotArea, out string totKhtAcre, out string totKhtAju);
            rptTotalKhatianAcre.Text = totKhtAcre == "০" ? "" : totKhtAcre;
            rptTotalKhatianAjutangsho.Text = totKhtAju;

            // Print Source (Terminal, User, Session, Time)
            string machineName = Environment.MachineName;
            string userName = UserSession.CurrentUsername ?? Environment.UserName;
            string printTime = DateTime.Now.ToString("dd-MMM-yyyy hh:mm:ss tt", System.Globalization.CultureInfo.InvariantCulture);
            rptPrintSource.Text = $"Print Source: {machineName}, {userName}, {printTime}";
        }

        private void RenderKhatianQrCode(string payload)
        {
            if (imgQrCode == null) return;
            if (bdQrCode != null) bdQrCode.ToolTip = payload;
            if (string.Equals(_lastQrPayload, payload, StringComparison.Ordinal) && imgQrCode.Source != null)
                return;

            bool[,] matrix = QrCodeHelper.Encode(payload);
            int size = matrix.GetLength(0);

            var wb = new System.Windows.Media.Imaging.WriteableBitmap(
                size, size, 96, 96, System.Windows.Media.PixelFormats.Bgr24, null);
            int stride = size * 3;
            byte[] pixels = new byte[size * stride];

            for (int y = 0; y < size; y++)
            {
                int rowOffset = y * stride;
                for (int x = 0; x < size; x++)
                {
                    byte val = matrix[y, x] ? (byte)0 : (byte)255;
                    int idx = rowOffset + x * 3;
                    pixels[idx] = val;
                    pixels[idx + 1] = val;
                    pixels[idx + 2] = val;
                }
            }

            wb.WritePixels(new Int32Rect(0, 0, size, size), pixels, stride, 0);
            wb.Freeze();
            imgQrCode.Source = wb;
            _lastQrPayload = payload;
        }

        #endregion

        #region ================= FULLSCREEN KHATIAN VIEW & NAVIGATION =================

        private sealed class FsKhatianOption
        {
            public int Index { get; set; }
            public string CurrentKhatian { get; set; } = string.Empty;
            public string DisplayText { get; set; } = string.Empty;
        }

        private void PopulateFullscreenKhatianDropdown(DataTable dtKhatians)
        {
            var options = new List<FsKhatianOption>(dtKhatians.Rows.Count);
            for (int i = 0; i < dtKhatians.Rows.Count; i++)
            {
                string kht = dtKhatians.Rows[i]["CurrentKhatian"]?.ToString() ?? string.Empty;
                options.Add(new FsKhatianOption
                {
                    Index = i,
                    CurrentKhatian = kht,
                    DisplayText = $"খতিয়ান নং {BanglaNumberConverter.ToBanglaDigit(kht)}"
                });
            }

            _isSyncingFsSelection = true;
            try
            {
                cmbFsKhatianList.ItemsSource = options;
            }
            finally
            {
                _isSyncingFsSelection = false;
            }

            UpdateFullscreenNavState();
        }

        private void SyncFullscreenSelectionFromGrid()
        {
            if (cmbFsKhatianList == null) return;

            _isSyncingFsSelection = true;
            try
            {
                int idx = dgKhatians.SelectedIndex;
                if (idx >= 0 && idx < cmbFsKhatianList.Items.Count)
                {
                    cmbFsKhatianList.SelectedIndex = idx;
                }
                else
                {
                    cmbFsKhatianList.SelectedIndex = -1;
                }
            }
            finally
            {
                _isSyncingFsSelection = false;
            }

            UpdateFullscreenNavState();
        }

        private void UpdateFullscreenNavState()
        {
            if (txtFsKhatianPosition == null || btnFsPrevKhatian == null || btnFsNextKhatian == null) return;

            int total = dgKhatians.Items.Count;
            int idx = dgKhatians.SelectedIndex;

            if (total <= 0 || idx < 0)
            {
                txtFsKhatianPosition.Text = "০ / ০";
                btnFsPrevKhatian.IsEnabled = false;
                btnFsNextKhatian.IsEnabled = false;
                return;
            }

            txtFsKhatianPosition.Text = $"{BanglaNumberConverter.ToBanglaDigit(idx + 1)} / {BanglaNumberConverter.ToBanglaDigit(total)}";
            btnFsPrevKhatian.IsEnabled = idx > 0;
            btnFsNextKhatian.IsEnabled = idx < total - 1;
        }

        private void BtnEnterFullscreen_Click(object sender, RoutedEventArgs e)
        {
            EnterFullscreenMode();
        }

        private void BtnExitFullscreen_Click(object sender, RoutedEventArgs e)
        {
            ExitFullscreenMode();
        }

        private void EnterFullscreenMode()
        {
            if (_isFullscreenMode) return;
            _isFullscreenMode = true;

            if (rbKhatianView != null && rbKhatianView.IsChecked != true)
            {
                rbKhatianView.IsChecked = true;
            }

            if (colLeftMaster.Width.IsAbsolute && colLeftMaster.Width.Value > 0)
            {
                _savedLeftColWidth = colLeftMaster.Width.Value;
            }

            topHeaderBorder.Visibility = Visibility.Collapsed;
            bottomStatusBorder.Visibility = Visibility.Collapsed;
            brandingFooterBorder.Visibility = Visibility.Collapsed;
            leftMasterPane.Visibility = Visibility.Collapsed;
            mainGridSplitter.Visibility = Visibility.Collapsed;

            colLeftMaster.MinWidth = 0;
            colLeftMaster.Width = new GridLength(0);
            colSplitter.Width = new GridLength(0);

            pnlKhatianView.Margin = new Thickness(0);
            pnlKhatianView.CornerRadius = new CornerRadius(0);
            pnlKhatianView.BorderThickness = new Thickness(0);
            pnlKhatianView.Padding = new Thickness(8);

            pnlKhatianNormalToolbar.Visibility = Visibility.Collapsed;
            pnlFullscreenTopBar.Visibility = Visibility.Visible;

            WindowState = WindowState.Maximized;

            SyncFullscreenSelectionFromGrid();
            Dispatcher.BeginInvoke(new Action(FitKhatianToWidth), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private void ExitFullscreenMode()
        {
            if (!_isFullscreenMode) return;
            _isFullscreenMode = false;

            pnlFullscreenTopBar.Visibility = Visibility.Collapsed;
            pnlKhatianNormalToolbar.Visibility = Visibility.Visible;

            pnlKhatianView.Margin = new Thickness(0, 12, 12, 12);
            pnlKhatianView.CornerRadius = new CornerRadius(8);
            pnlKhatianView.BorderThickness = new Thickness(1);
            pnlKhatianView.Padding = new Thickness(14);

            colLeftMaster.MinWidth = 420;
            colLeftMaster.Width = new GridLength(_savedLeftColWidth > 0 ? _savedLeftColWidth : 490);
            colSplitter.Width = new GridLength(6);

            leftMasterPane.Visibility = Visibility.Visible;
            mainGridSplitter.Visibility = Visibility.Visible;
            topHeaderBorder.Visibility = Visibility.Visible;
            bottomStatusBorder.Visibility = Visibility.Visible;
            brandingFooterBorder.Visibility = Visibility.Visible;

            Dispatcher.BeginInvoke(new Action(FitKhatianToWidth), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private void BtnFsPrevKhatian_Click(object sender, RoutedEventArgs e)
        {
            if (dgKhatians.SelectedIndex > 0)
            {
                dgKhatians.SelectedIndex--;
                dgKhatians.ScrollIntoView(dgKhatians.SelectedItem);
            }
        }

        private void BtnFsNextKhatian_Click(object sender, RoutedEventArgs e)
        {
            if (dgKhatians.SelectedIndex >= 0 && dgKhatians.SelectedIndex < dgKhatians.Items.Count - 1)
            {
                dgKhatians.SelectedIndex++;
                dgKhatians.ScrollIntoView(dgKhatians.SelectedItem);
            }
        }

        private void CmbFsKhatianList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isSyncingFsSelection) return;
            if (cmbFsKhatianList.SelectedItem is FsKhatianOption opt && opt.Index >= 0 && opt.Index < dgKhatians.Items.Count)
            {
                dgKhatians.SelectedIndex = opt.Index;
                dgKhatians.ScrollIntoView(dgKhatians.SelectedItem);
            }
        }

        private void ViewRecordsWindow_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (!_isFullscreenMode) return;

            if (e.Key == Key.Escape)
            {
                ExitFullscreenMode();
                e.Handled = true;
            }
            else if (e.Key == Key.Left && cmbFsKhatianList?.IsDropDownOpen != true)
            {
                BtnFsPrevKhatian_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
            else if (e.Key == Key.Right && cmbFsKhatianList?.IsDropDownOpen != true)
            {
                BtnFsNextKhatian_Click(this, new RoutedEventArgs());
                e.Handled = true;
            }
        }

        #endregion
    }

    /// <summary>
    /// Data model representing a single combined row of Bangladesh Form 5462
    /// (DevResource\RptKhatian01dw - Copy.rdlc specification).
    /// </summary>
    public class KhatianReportRow
    {
        public string OwnerDetails { get; set; } = string.Empty;
        public string OwnerShare { get; set; } = string.Empty;
        public string FormerPlot { get; set; } = string.Empty;
        public string CurrentPlot { get; set; } = string.Empty;
        public string AgriClass_4Ka { get; set; } = string.Empty;
        public string NonAgriClass_4Kha { get; set; } = string.Empty;
        public string LocalName_4Ga { get; set; } = string.Empty;
        public string TotalPlotAcre { get; set; } = string.Empty;
        public string TotalPlotAjutangsho { get; set; } = string.Empty;
        public string KhatianShare { get; set; } = string.Empty;
        public string KhatianPlotAcre { get; set; } = string.Empty;
        public string KhatianPlotAjutangsho { get; set; } = string.Empty;
        public string Remarks { get; set; } = string.Empty;
    }
}
