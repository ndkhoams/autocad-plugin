using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.PlottingServices;
using Autodesk.AutoCAD.Runtime;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Exception = System.Exception; // tránh nhầm với Autodesk.AutoCAD.Runtime.Exception

namespace CADtools
{
    // File UI: chỉ chứa WinForms + binding. Logic AutoCAD/plot nằm ở SheetBlockPlotLogic.cs
    public class SheetBlockPlotForm : Form
    {
        private readonly Document _doc;
        private readonly Editor _ed;

        private TextBox _txtBlockName;
        private Button _btnPickBlock;
        private Button _btnPickLine;
        private Label _lblLineLayer;
        private Button _btnRefresh;
        private Button _btnFilterWindow;
        private Button _btnBrowseOut;
        private TextBox _txtOutDir;
        private CheckBox _chkCombinePdf;
        private TextBox _txtCombinedPdfName;
        private ComboBox _cbPaper;
        private ComboBox _cbStyle;
        private ComboBox _cbSortOrder;
        private ComboBox _cbCompareCorner;
        private ComboBox _cbFunction;
        private Button _btnPickAgain;
        private string _blockName = "KHUNG";
        // Fit luôn bật -> bỏ checkbox khỏi UI
        private DataGridView _grid;
        private Button _btnPrint;
        private Button _btnClose;
        private Label _lblSelInfo;
        private Label _printStatus;
        private ProgressBar _printProgress;

        private CardPanel _card1;
        private CardPanel _card2;
        private Label _lblSort;
        private Label _lblCorner;
        private Button _btnSelAll;
        private Button _btnSelNone;
        private Button _btnExport;

        // Trạng thái thu gọn theo Hạng mục (UI state)
        private readonly Dictionary<string, bool> _hmCollapsed =
            new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        // Filter theo vùng quét: lưu handle các block nằm trong selection (null = không lọc)
        private HashSet<string> _windowFilterHandles = null;

        // Chế độ nguồn khung (2 chế độ LOẠI TRỪ nhau):
        // null = chế độ BLOCK (quét block theo tên khung); khác null = chế độ LINE
        // (quét LINE thuộc layer này — layer học từ 1 line mẫu người dùng pick).
        private string _lineLayer = null;

        // Layer LINE mặc định khi người dùng quét vùng mà chưa chọn khung/LINE trước:
        // các frame LINE trên layer này được hiểu là khung (bản vẽ của người dùng hay dùng KCS_Plotter).
        private const string DefaultLineLayer = "KCS_Plotter";

        // Đã chọn nguồn khung hay chưa (bấm "Chọn khung" hoặc "Chọn LINE" thành công).
        // Chỉ dùng để quyết định mặc định ở lần "Chọn vùng in" đầu tiên.
        private bool _sourcePicked = false;

        // Map hiển thị khổ giấy (A0/A1/A2/A3) -> canonical media name (ISO_full_bleed_...)
        private readonly Dictionary<string, string> _paperMediaMap =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "A0", "ISO_full_bleed_A0_(1189.00_x_841.00_MM)" },
                { "A1", "ISO_full_bleed_A1_(841.00_x_594.00_MM)" },
                { "A2", "ISO_full_bleed_A2_(594.00_x_420.00_MM)" },
                { "A3", "ISO_full_bleed_A3_(420.00_x_297.00_MM)" },
            };

        // Logic instance
        private readonly SheetBlockPlotLogic _logic;

        // UI giữ list items để bind
        private readonly List<SheetBlockPlotLogic.BlockItem> _items =
            new List<SheetBlockPlotLogic.BlockItem>();

        private static bool IsModelLayout(string layoutName)
        {
            return string.Equals((layoutName ?? "").Trim(), "Model", StringComparison.OrdinalIgnoreCase);
        }

        private sealed class PosEntry
        {
            public SheetBlockPlotLogic.BlockItem Item;
            public int Index;
            public double Left;
            public double Top;
            public double Height;
            public double Width;
        }

        // Thứ tự in y hệt KCS Plotter: 3 kiểu duyệt + góc so sánh (góc của khung dùng để so vị trí).
        private enum SbpSortMode { RowsTopDown, RowsBottomUp, Columns }

        private static List<SheetBlockPlotLogic.BlockItem> SortByPosition(List<SheetBlockPlotLogic.BlockItem> items, SbpSortMode mode, bool useBottomLeft)
        {
            var positioned = items
                .Select((item, index) => new PosEntry
                {
                    Item = item,
                    Index = index,
                    Left = item == null ? 0 : item.Window.MinPoint.X,
                    Top = item == null ? 0 : (useBottomLeft ? item.Window.MinPoint.Y : item.Window.MaxPoint.Y),
                    Height = item == null ? 0 : item.Window.MaxPoint.Y - item.Window.MinPoint.Y,
                    Width = item == null ? 0 : item.Window.MaxPoint.X - item.Window.MinPoint.X
                })
                .OrderByDescending(x => x.Top)
                .ToList();
            if (positioned.Count == 0) return new List<SheetBlockPlotLogic.BlockItem>();

            double typicalHeight = positioned
                .Where(x => x.Height > 1e-6)
                .Select(x => x.Height)
                .DefaultIfEmpty(1.0)
                .OrderBy(x => x)
                .ElementAt(positioned.Count / 2);
            double rowTolerance = Math.Max(1e-6, typicalHeight * 0.25);

            var rows = new List<List<PosEntry>>();
            foreach (var entry in positioned)
            {
                var row = rows.FirstOrDefault(r => Math.Abs(r[0].Top - entry.Top) <= rowTolerance);
                if (row == null)
                {
                    row = new List<PosEntry>();
                    rows.Add(row);
                }
                row.Add(entry);
            }

            if (mode != SbpSortMode.Columns)
            {
                // Hàng ngang (KCS icon 1: trên->dưới; icon 2: dưới->lên): gom thành HÀNG theo Top,
                // trong mỗi hàng xếp từ trái sang phải.
                var result = new List<SheetBlockPlotLogic.BlockItem>();
                var orderedRows = mode == SbpSortMode.RowsBottomUp
                    ? rows.OrderBy(r => r[0].Top)
                    : rows.OrderByDescending(r => r[0].Top);
                foreach (var row in orderedRows)
                {
                    result.AddRange(row
                        .OrderBy(x => x.Left)
                        .ThenBy(x => x.Index)
                        .Select(x => x.Item));
                }
                return result;
            }

            // Cột dọc (KCS icon 3): gom thành CỘT theo Left (tolerance 25% bề rộng trung vị),
            // cột xếp từ trái sang phải, trong mỗi cột xếp từ trên xuống dưới.
            var byLeft = positioned.OrderBy(x => x.Left).ToList();
            double typicalWidth = byLeft
                .Where(x => x.Width > 1e-6)
                .Select(x => x.Width)
                .DefaultIfEmpty(1.0)
                .OrderBy(x => x)
                .ElementAt(positioned.Count / 2);
            double colTolerance = Math.Max(1e-6, typicalWidth * 0.25);

            var columns = new List<List<PosEntry>>();
            foreach (var entry in byLeft)
            {
                var col = columns.FirstOrDefault(c => Math.Abs(c[0].Left - entry.Left) <= colTolerance);
                if (col == null)
                {
                    col = new List<PosEntry>();
                    columns.Add(col);
                }
                col.Add(entry);
            }

            var colResult = new List<SheetBlockPlotLogic.BlockItem>();
            foreach (var col in columns.OrderBy(c => c[0].Left))
            {
                colResult.AddRange(col
                    .OrderByDescending(x => x.Top)
                    .ThenBy(x => x.Index)
                    .Select(x => x.Item));
            }
            return colResult;
        }

        private sealed class NaturalStringComparer : System.Collections.Generic.IComparer<string>
        {
            public int Compare(string a, string b)
            {
                if (a == null && b == null) return 0;
                if (a == null) return -1;
                if (b == null) return 1;
                int i = 0, j = 0;
                while (i < a.Length && j < b.Length)
                {
                    bool da = char.IsDigit(a[i]);
                    bool db = char.IsDigit(b[j]);
                    if (da && db)
                    {
                        int si = i, sj = j;
                        while (i < a.Length && char.IsDigit(a[i])) i++;
                        while (j < b.Length && char.IsDigit(b[j])) j++;
                        string na = a.Substring(si, i - si).TrimStart('0');
                        string nb = b.Substring(sj, j - sj).TrimStart('0');
                        if (na.Length != nb.Length) return na.Length.CompareTo(nb.Length);
                        int cmp = string.Compare(na, nb, StringComparison.Ordinal);
                        if (cmp != 0) return cmp;
                    }
                    else
                    {
                        int cmp = char.ToUpperInvariant(a[i]).CompareTo(char.ToUpperInvariant(b[j]));
                        if (cmp != 0) return cmp;
                        i++; j++;
                    }
                }
                return a.Length.CompareTo(b.Length);
            }
        }

        public SheetBlockPlotForm(Document doc)
        {
            _doc = doc;
            _ed = doc.Editor;
            _logic = new SheetBlockPlotLogic(doc);

            Text = "Sheet Block Plotter - Build"
                + UpdateCommands.BuildTimeLocal.ToString("yyyyMMdd-HHmmss") + " ©KhoaND";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(1240, 760);
            MinimumSize = new Size(940, 620);
            Font = new System.Drawing.Font("Segoe UI", 9.5f);
            BackColor = Color.FromArgb(250, 250, 250);

            int y = 10;
            Controls.Add(new Label { Left = 10, Top = y + 4, Width = 140, Height = 24, Text = "Block Khung Tên:", TextAlign = ContentAlignment.MiddleLeft });
            _txtBlockName = new TextBox { Left = 150, Top = y, Width = 150, Height = 28, Text = "KHUNG" };
            Controls.Add(_txtBlockName);

            _btnPickBlock = new RoundedButton { Left = 302, Top = y, Width = 150, Height = 28, Text = "Chọn khung" };
            _btnPickBlock.Click += (s, e) => PickBlockName();
            Controls.Add(_btnPickBlock);

            _btnPickLine = new RoundedButton { Left = 460, Top = y, Width = 150, Height = 28, Text = "Chọn LINE" };
            _btnPickLine.Click += (s, e) => PickLineLayer();
            Controls.Add(_btnPickLine);

            // Nhãn hiện tên layer của line mẫu khi đang ở chế độ LINE (chế độ Block thì để trống)
            _lblLineLayer = new Label { Left = 880, Top = y + 4, Width = 330, Height = 24, Text = "" };
            Controls.Add(_lblLineLayer);

            _btnFilterWindow = new RoundedButton { Left = 618, Top = y, Width = 150, Height = 28, Text = "Chọn vùng in" };
            _btnFilterWindow.Click += (s, e) => FilterByWindow();
            Controls.Add(_btnFilterWindow);

            _btnRefresh = new RoundedButton { Left = 776, Top = y, Width = 90, Height = 28, Text = "Search" };
            _btnRefresh.Click += (s, e) => RefreshList();
            Controls.Add(_btnRefresh);

            // Dời nhóm Paper/Nét in sang phải để không bị đè với nút "Lọc vùng"
            Controls.Add(new Label { Left = 745, Top = y + 4, Width = 75, Height = 24, Text = "Khổ giấy:", TextAlign = ContentAlignment.MiddleLeft });
            _cbPaper = new ComboBox { Left = 820, Top = y, Width = 100, Height = 28, DropDownStyle = ComboBoxStyle.DropDownList };
            Controls.Add(_cbPaper);

            Controls.Add(new Label { Left = 880, Top = y + 4, Width = 60, Height = 24, Text = "Nét in:", TextAlign = ContentAlignment.MiddleLeft });
            _cbStyle = new ComboBox { Left = 940, Top = y, Width = 290, Height = 28, DropDownStyle = ComboBoxStyle.DropDownList };
            Controls.Add(_cbStyle);

            // Dropdown chọn thứ tự sắp xếp khung, y hệt KCS Plotter (đặt ở ô phải hàng 1 trong ApplyResponsiveLayout):
            // 3 kiểu duyệt (hàng ngang trên->dưới, hàng ngang dưới->lên, cột dọc trái->phải)
            // + góc so sánh (trên-trái / dưới-trái). Mặc định = lựa chọn của KCS (hàng ngang trên->dưới, góc trên-trái).
            _cbSortOrder = new ComboBox { Left = 940, Top = y, Width = 300, Height = 28, DropDownStyle = ComboBoxStyle.DropDownList };
            _cbSortOrder.Items.Add("Hàng ngang: từ trên xuống dưới");
            _cbSortOrder.Items.Add("Hàng ngang: từ dưới lên trên");
            _cbSortOrder.Items.Add("Cột dọc: từ trái sang phải");
            _cbSortOrder.SelectedIndex = 0; // mặc định = KCS (hàng ngang, trên->dưới, trái->phải)
            _cbSortOrder.DropDownWidth = 320;
            _cbSortOrder.SelectedIndexChanged += (s, e) => ResSortCurrentList();

            _cbCompareCorner = new ComboBox { Left = 940, Top = y, Width = 300, Height = 28, DropDownStyle = ComboBoxStyle.DropDownList };
            _cbCompareCorner.Items.Add("Góc trên - Bên trái");
            _cbCompareCorner.Items.Add("Góc dưới - Bên trái");
            _cbCompareCorner.SelectedIndex = 0; // mặc định = KCS (góc trên-trái)
            _cbCompareCorner.DropDownWidth = 320;
            _cbCompareCorner.SelectedIndexChanged += (s, e) => ResSortCurrentList();

            // Fit luôn bật -> bỏ checkbox (không hiển thị)

            y += 38;
            Controls.Add(new Label { Left = 10, Top = y + 4, Width = 140, Height = 24, Text = "Output folder:", TextAlign = ContentAlignment.MiddleLeft });
            _txtOutDir = new TextBox { Left = 150, Top = y, Width = 670, Height = 28, Text = DefaultOutDir() };
            Controls.Add(_txtOutDir);
            _chkCombinePdf = new CheckBox
            {
                Text = "Gộp thành 1 PDF:",
                AutoSize = true,
                TextAlign = ContentAlignment.MiddleLeft
            };
            _txtCombinedPdfName = new TextBox
            {
                Text = "SBP_Combined.pdf",
                Enabled = false
            };
            _chkCombinePdf.CheckedChanged += (s, e) => _txtCombinedPdfName.Enabled = _chkCombinePdf.Checked;
            _btnBrowseOut = new RoundedButton { Left = 830, Top = y, Width = 40, Height = 28, Text = "..." };
            _btnBrowseOut.Click += (s, e) =>
            {
                // Hộp chọn thư mục thật (FolderPicker): mở tới đâu bấm nút chọn
                // là lấy đúng thư mục đó, kể cả Desktop — không còn mẹo tên file giả.
                string picked = FolderPicker.PickFolder(this, "Chọn thư mục lưu PDF", _txtOutDir.Text);
                if (!string.IsNullOrEmpty(picked)) _txtOutDir.Text = picked;
            };
            Controls.Add(_btnBrowseOut);

            y += 40;
            _grid = new DataGridView
            {
                Left = 10,
                Top = y,
                Width = ClientSize.Width - 20,
                Height = ClientSize.Height - y - 70,
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                AllowUserToAddRows = false,
                RowHeadersVisible = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                // Chỉ highlight ô đang chọn, không highlight cả hàng
                SelectionMode = DataGridViewSelectionMode.CellSelect,
                MultiSelect = false,
                ReadOnly = false
            };

            // Fix hiển thị: header bị che + dòng data thấp
            _grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.EnableResizing;
            _grid.ColumnHeadersHeight = 34;
            _grid.RowTemplate.Height = 26;
            _grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None;
            _grid.AllowUserToResizeRows = false;
            _grid.EnableHeadersVisualStyles = false;

            // Cột In: gọn và canh giữa (giống SSP)
            var colSel = new DataGridViewCheckBoxColumn { Name = "Sel", HeaderText = "In", Width = 50, FillWeight = 50 };
            colSel.ReadOnly = false;
            _grid.Columns.Add(colSel);

            // Cột STT: dùng TextBox để giống SSP (không có border kiểu button)
            _grid.Columns.Add(new DataGridViewTextBoxColumn
            {
                Name = "Stt",
                HeaderText = "STT",
                Width = 50,
                FillWeight = 50,
                ReadOnly = true,
                SortMode = DataGridViewColumnSortMode.NotSortable
            });
            // ATT editable
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "HangMuc", HeaderText = "HẠNG MỤC", FillWeight = 180, ReadOnly = false, SortMode = DataGridViewColumnSortMode.NotSortable });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "KyHieu", HeaderText = "KÝ HIỆU BẢN VẼ", FillWeight = 120, ReadOnly = false, SortMode = DataGridViewColumnSortMode.NotSortable });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "TenBanVe", HeaderText = "TÊN BẢN VẼ", FillWeight = 260, ReadOnly = false, SortMode = DataGridViewColumnSortMode.NotSortable });
            _grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "PdfName", HeaderText = "TÊN FILE PDF", FillWeight = 220, ReadOnly = true });

            // Style 2 cột đầu giống SSP
            try
            {
                _grid.Columns["Sel"].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
                _grid.Columns["Stt"].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
                _grid.Columns["Stt"].DefaultCellStyle.Padding = new Padding(0);

                // Giống SSP: cột STT không hiện khung/ô selection dạng "box"
                _grid.Columns["Stt"].DefaultCellStyle.SelectionBackColor = _grid.Columns["Stt"].DefaultCellStyle.BackColor;
                _grid.Columns["Stt"].DefaultCellStyle.SelectionForeColor = _grid.Columns["Stt"].DefaultCellStyle.ForeColor;

                // Giữ đường kẻ ngăn cột (vertical grid lines)
                _grid.CellBorderStyle = DataGridViewCellBorderStyle.Single;
                _grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
                _grid.GridColor = Color.Silver;
            }
            catch { }

            _grid.CurrentCellDirtyStateChanged += (s, e) =>
            {
                if (_grid.IsCurrentCellDirty) _grid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            };
            _grid.CellValueChanged += (s, e) => { if (e != null && e.ColumnIndex >= 0) UpdateSelectionInfo(); };
            _grid.CellEndEdit += (s, e) =>
            {
                try
                {
                    if (e == null || e.RowIndex < 0 || e.ColumnIndex < 0) return;
                    var row = _grid.Rows[e.RowIndex];
                    if (row == null) return;

                    // Bỏ dòng header hạng mục
                    string tag = Convert.ToString(row.Tag ?? "");
                    if (!string.IsNullOrWhiteSpace(tag) && tag.StartsWith("HM:", StringComparison.OrdinalIgnoreCase)) return;

                    var it = row.Tag as SheetBlockPlotLogic.BlockItem;
                    if (it == null) return;

                    string col = _grid.Columns[e.ColumnIndex].Name;
                    if (col != "KyHieu" && col != "HangMuc" && col != "TenBanVe") return;

                    string newVal = Convert.ToString(row.Cells[col].Value ?? "");
                    newVal = (newVal ?? "").Trim();

                    if (col == "KyHieu") it.KyHieu = newVal;
                    if (col == "HangMuc") it.HangMuc = newVal;
                    if (col == "TenBanVe") it.TenBanVe = newVal;

                    // Update lại tên PDF theo logic hiện tại
                    it.PdfName = BuildDefaultPdfName(it, ParseDisplayedStt(row));
                    try { row.Cells["PdfName"].Value = it.PdfName; } catch { }

                    // Ghi ngược vào block (logic)
                    _logic.WriteBackAttributes(it);
                }
                catch { }
            };
            _grid.CellClick += (s, e) =>
            {
                try
                {
                    if (e == null || e.RowIndex < 0 || e.ColumnIndex < 0) return;
                    var row = _grid.Rows[e.RowIndex];
                    if (row == null) return;
                    string tag = Convert.ToString(row.Tag ?? "");
                    if (string.IsNullOrWhiteSpace(tag) || !tag.StartsWith("HM:", StringComparison.OrdinalIgnoreCase)) return;
                    string hm = tag.Substring(3);
                    if (string.IsNullOrWhiteSpace(hm)) return;

                    string col = _grid.Columns[e.ColumnIndex].Name;

                    // Bấm +/- để bung/thu (nằm trong ô STT)
                    if (col == "Stt")
                    {
                        ToggleHangMucCollapse(hm);
                        return;
                    }

                    // Tick ở dòng header để chọn/bỏ chọn cả hạng mục (giống SSP)
                    if (col == "Sel")
                    {
                        bool want = false;
                        try { want = Convert.ToBoolean(row.Cells["Sel"].EditedFormattedValue ?? false); } catch { want = false; }
                        SelectHangMuc(hm, want);
                        return;
                    }
                }
                catch { }
            };

            Controls.Add(_grid);

            // Nút chọn/bỏ chọn tất cả + xuất excel (CSV)
            _btnSelAll = new RoundedButton { Left = 10, Top = ClientSize.Height - 44, Width = 110, Height = 32, Text = "Chọn tất cả", Anchor = AnchorStyles.Left | AnchorStyles.Bottom };
            _btnSelAll.Click += (s, e) => SetAllSelection(true);
            Controls.Add(_btnSelAll);

            _btnSelNone = new RoundedButton { Left = 125, Top = ClientSize.Height - 44, Width = 110, Height = 32, Text = "Bỏ chọn", Anchor = AnchorStyles.Left | AnchorStyles.Bottom };
            _btnSelNone.Click += (s, e) => SetAllSelection(false);
            Controls.Add(_btnSelNone);

            _btnExport = new RoundedButton { Left = 240, Top = ClientSize.Height - 44, Width = 110, Height = 32, Text = "Xuất Excel", Anchor = AnchorStyles.Left | AnchorStyles.Bottom };
            _btnExport.Click += (s, e) => ExportCsv();
            Controls.Add(_btnExport);

            _lblSelInfo = new Label { Left = 360, Top = ClientSize.Height - 44, Width = 260, Height = 32, Text = "", Anchor = AnchorStyles.Left | AnchorStyles.Bottom, TextAlign = ContentAlignment.MiddleLeft };
            Controls.Add(_lblSelInfo);

            _printStatus = new Label { Text = "Sẵn sàng", Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
            _printProgress = new ProgressBar { Dock = DockStyle.Fill, Minimum = 0, Maximum = 100, Value = 0, Style = ProgressBarStyle.Continuous };

            _btnPrint = new RoundedButton { Left = ClientSize.Width - 240, Top = ClientSize.Height - 44, Width = 110, Height = 32, Text = "In PDF", Anchor = AnchorStyles.Right | AnchorStyles.Bottom };
            _btnPrint.Click += (s, e) => PrintSelected();
            Controls.Add(_btnPrint);

            _btnClose = new RoundedButton { Left = ClientSize.Width - 120, Top = ClientSize.Height - 44, Width = 110, Height = 32, Text = "Đóng", Anchor = AnchorStyles.Right | AnchorStyles.Bottom };
            _btnClose.Click += (s, e) => { try { this.Close(); } catch { } }; // modeless: DialogResult khong tu dong dong form
            Controls.Add(_btnClose);
            CancelButton = _btnClose;

            RefreshList();
            UpdateSelectionInfo();
            LoadPlotUiLists();
            ApplyResponsiveLayout();
        }

        private void ApplyResponsiveLayout()
        {
            Controls.Clear();

            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(14, 8, 14, 4),
                ColumnCount = 1,
                RowCount = 4,
                BackColor = BackColor
            };
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 196));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));

            // Hang tren: 2 card ngang nhau (1. Khung ten & quet block / 2. Xuat PDF), kieu VietconSoft nhu SSP
            var top = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0), Padding = new Padding(0) };
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            top.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            var card1 = MakeCard("1. Khung tên & quét block");
            _card1 = card1;
            card1.Margin = new Padding(0, 0, 4, 0);

            card1.Controls.Add(FieldLabel("Khung tên", 14, 31, 200));
            _txtBlockName.Left = 14; _txtBlockName.Top = 62; _txtBlockName.Width = 574; _txtBlockName.Height = 25;
            _txtBlockName.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            card1.Controls.Add(_txtBlockName);
            // Go tay ten khung o che do Block thi ghi nho de khoi phuc sau khi thoat che do LINE
            _txtBlockName.TextChanged += (s, e) => { if (string.IsNullOrWhiteSpace(_lineLayer)) _blockName = _txtBlockName.Text; };
            // Dropdown chon chuc nang thay 2 nut Chon khung / Chon LINE: chon muc nao chay chuc nang do
            _cbFunction = new ComboBox { Left = 14, Top = 93, Width = 137, Height = 28, DropDownStyle = ComboBoxStyle.DropDownList };
            _cbFunction.Items.AddRange(new object[] { "Chọn khung", "Chọn LINE" });
            _cbFunction.SelectedIndex = string.IsNullOrWhiteSpace(_lineLayer) ? 0 : 1;
            _cbFunction.SelectionChangeCommitted += (s, e) =>
            {
                if (_cbFunction.SelectedIndex == 0) PickBlockName(); else PickLineLayer();
                UpdateModeDisplay(); // dong bo dropdown theo che do thuc (phong khi huy pick bang ESC)
            };
            _cbFunction.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            card1.Controls.Add(_cbFunction);
            // Nut Chon: quay lai ban ve pick block/LINE theo chuc nang dang chon (ke ca chon lai cung chuc nang)
            _btnPickAgain = new RoundedButton { Text = "Chọn" };
            _btnPickAgain.Click += (s, e) =>
            {
                if (_cbFunction.SelectedIndex == 0) PickBlockName(); else PickLineLayer();
                UpdateModeDisplay();
            };
            PlaceBtn(card1, _btnPickAgain, 159, 93, 137);
            PlaceBtn(card1, _btnFilterWindow, 304, 93, 137);
            PlaceBtn(card1, _btnRefresh, 449, 93, 137);
            StylePrimary(_btnRefresh); // Search mau xanh primary cho noi bat nhu nut In PDF
            _lblSort = FieldLabel("Sắp xếp", 14, 127, 240); card1.Controls.Add(_lblSort);
            _cbSortOrder.Left = 14; _cbSortOrder.Top = 160; _cbSortOrder.Width = 283; _cbSortOrder.Height = 25;
            _cbSortOrder.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            card1.Controls.Add(_cbSortOrder);
            _lblCorner = FieldLabel("Góc so sánh", 305, 127, 240); card1.Controls.Add(_lblCorner);
            _cbCompareCorner.Left = 305; _cbCompareCorner.Top = 160; _cbCompareCorner.Width = 283; _cbCompareCorner.Height = 25;
            _cbCompareCorner.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            card1.Controls.Add(_cbCompareCorner);
            top.Controls.Add(card1, 0, 0);
            UpdateModeDisplay();

            var card2 = MakeCard("2. Xuất PDF");
            _card2 = card2;
            card2.Margin = new Padding(4, 0, 0, 0);

            card2.Controls.Add(FieldLabel("Thư mục PDF", 14, 31, 300));
            _txtOutDir.Left = 14; _txtOutDir.Top = 62; _txtOutDir.Width = 516; _txtOutDir.Height = 25;
            _txtOutDir.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            card2.Controls.Add(_txtOutDir);
            _btnBrowseOut.Left = 538; _btnBrowseOut.Top = 61; _btnBrowseOut.Width = 48; _btnBrowseOut.Height = 27;
            _btnBrowseOut.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            StyleSecondary(_btnBrowseOut);
            card2.Controls.Add(_btnBrowseOut);
            card2.Controls.Add(FieldLabel("Khổ giấy", 14, 94, 90));
            _cbPaper.Left = 14; _cbPaper.Top = 127; _cbPaper.Width = 150; _cbPaper.Height = 25;
            _cbPaper.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            card2.Controls.Add(_cbPaper);
            card2.Controls.Add(FieldLabel("Nét in", 172, 94, 240));
            _cbStyle.Left = 172; _cbStyle.Top = 127; _cbStyle.Width = 416; _cbStyle.Height = 25;
            _cbStyle.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            try { _cbStyle.DropDownWidth = 300; } catch { }
            card2.Controls.Add(_cbStyle);
            _chkCombinePdf.Left = 14; _chkCombinePdf.Top = 164; _chkCombinePdf.AutoSize = true;
            card2.Controls.Add(_chkCombinePdf);
            _txtCombinedPdfName.Left = 170; _txtCombinedPdfName.Top = 162; _txtCombinedPdfName.Width = 260; _txtCombinedPdfName.Height = 25;
            _txtCombinedPdfName.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            card2.Controls.Add(_txtCombinedPdfName);
            // Nut In PDF nam trong Card2, cung hang voi o ten file gop (ben phai)
            _btnPrint.Left = 438; _btnPrint.Top = 160; _btnPrint.Width = 150; _btnPrint.Height = 29;
            _btnPrint.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            StylePrimary(_btnPrint);
            card2.Controls.Add(_btnPrint);
            top.Controls.Add(card2, 1, 0);
            root.Controls.Add(top, 0, 0);

            // Card3: Danh sach block
            var card3 = MakeCard("3. Danh sách block");
            _grid.Dock = DockStyle.None;
            _grid.Left = 14; _grid.Top = 42; _grid.Width = 574; _grid.Height = 124;
            _grid.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            _grid.BackgroundColor = Color.White;
            _grid.BorderStyle = BorderStyle.None;
            _grid.CellBorderStyle = DataGridViewCellBorderStyle.Single;
            _grid.GridColor = VcBorder;
            _grid.ColumnHeadersHeight = 36;
            _grid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
            {
                BackColor = Color.FromArgb(249, 250, 251),
                ForeColor = Color.FromArgb(55, 65, 81),
                Font = new System.Drawing.Font(Font, FontStyle.Bold),
                Alignment = DataGridViewContentAlignment.MiddleLeft,
                SelectionBackColor = Color.FromArgb(249, 250, 251),
                SelectionForeColor = Color.FromArgb(55, 65, 81)
            };
            _grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(220, 238, 227);
            _grid.DefaultCellStyle.SelectionForeColor = VcText;
            _grid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(252, 252, 253);
            card3.Controls.Add(_grid);
            root.Controls.Add(card3, 0, 1);

            var progressRow = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 2,
                RowCount = 1,
                Padding = new Padding(0, 2, 0, 2)
            };
            progressRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 420));
            progressRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            progressRow.Controls.Add(_printStatus, 0, 0);
            progressRow.Controls.Add(_printProgress, 1, 0);
            root.Controls.Add(progressRow, 0, 2);

            var footer = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, RowCount = 1, Padding = new Padding(0) };
            footer.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 108));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 108));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 108));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 108));
            StyleSecondary(_btnSelAll); StyleSecondary(_btnSelNone); StyleSecondary(_btnExport); StyleSecondary(_btnClose);
            PutButton(footer, _btnSelAll, 0, 0, 96);
            PutButton(footer, _btnSelNone, 1, 0, 96);
            PutButton(footer, _btnExport, 2, 0, 96);
            _lblSelInfo.Dock = DockStyle.Fill;
            _lblSelInfo.TextAlign = ContentAlignment.MiddleLeft;
            footer.Controls.Add(_lblSelInfo, 3, 0);
            PutButton(footer, _btnClose, 4, 0, 96);
            root.Controls.Add(footer, 0, 3);
            Controls.Add(root);
            _card1.Resize += (s, e) => LayoutSbpCards();
            _card2.Resize += (s, e) => LayoutSbpCards();
            LayoutSbpCards();
        }

        // PA4: control gian deu theo be ngang card khi form resize/maximize
        private void LayoutSbpCards()
        {
            try
            {
                if (_card1 != null)
                {
                    int w = _card1.ClientSize.Width;
                    if (w > 100)
                    {
                        _txtBlockName.Width = Math.Max(120, w - 28);
                        int bw = Math.Max(80, (w - 52) / 4);
                        if (_cbFunction != null) { _cbFunction.Left = 14; _cbFunction.Width = bw; }
                        if (_btnPickAgain != null) { _btnPickAgain.Left = 14 + (bw + 8); _btnPickAgain.Width = bw; }
                        _btnFilterWindow.Left = 14 + 2 * (bw + 8); _btnFilterWindow.Width = bw;
                        _btnRefresh.Left = 14 + 3 * (bw + 8); _btnRefresh.Width = bw;
                        int cw = Math.Max(120, (w - 36) / 2);
                        _cbSortOrder.Width = cw;
                        int left2 = 14 + cw + 8;
                        if (_lblCorner != null) _lblCorner.Left = left2;
                        _cbCompareCorner.Left = left2; _cbCompareCorner.Width = cw;
                    }
                }
                if (_card2 != null)
                {
                    int w = _card2.ClientSize.Width;
                    if (w > 100)
                    {
                        _cbStyle.Width = Math.Max(120, w - 186);
                        _txtOutDir.Width = Math.Max(120, w - 86);
                        _btnBrowseOut.Left = Math.Max(140, w - 64);
                        _txtCombinedPdfName.Width = Math.Max(80, w - 342);
                        _btnPrint.Left = Math.Max(180, w - 164);
                    }
                }
            }
            catch { }
        }

        private static void Put(TableLayoutPanel panel, Control control, int column, int row)
        {
            control.Dock = DockStyle.Fill;
            control.Margin = new Padding(0, 1, 7, 1);
            panel.Controls.Add(control, column, row);
        }

        private static void PutButton(TableLayoutPanel panel, Button button, int column, int row, int width)
        {
            button.Dock = DockStyle.None;
            button.Width = width;
            button.Height = 28;
            button.Anchor = AnchorStyles.Left | AnchorStyles.Top;
            button.Margin = new Padding(0, 3, 0, 0);
            panel.Controls.Add(button, column, row);
        }

        private static void AddSetupLabel(TableLayoutPanel panel, string text, int column, int row)
        {
            panel.Controls.Add(new Label
            {
                Text = text,
                Dock = DockStyle.Fill,
                AutoSize = false,
                AutoEllipsis = true,
                TextAlign = ContentAlignment.MiddleLeft,
                Margin = new Padding(0, 1, 7, 1)
            }, column, row);
        }

        private void SetAllSelection(bool value)
        {
            try
            {
                if (_grid == null) return;
                foreach (DataGridViewRow row in _grid.Rows)
                {
                    // bỏ dòng header HM
                    string tag = Convert.ToString(row.Tag ?? "");
                    if (!string.IsNullOrWhiteSpace(tag) && tag.StartsWith("HM:", StringComparison.OrdinalIgnoreCase)) continue;
                    try { row.Cells["Sel"].Value = value; } catch { }
                }
                UpdateSelectionInfo();
            }
            catch { }
        }

        private void SelectHangMuc(string hangMuc, bool value)
        {
            try
            {
                if (_grid == null) return;
                foreach (DataGridViewRow row in _grid.Rows)
                {
                    // bỏ dòng header HM
                    string tag = Convert.ToString(row.Tag ?? "");
                    if (!string.IsNullOrWhiteSpace(tag) && tag.StartsWith("HM:", StringComparison.OrdinalIgnoreCase)) continue;
                    var it = row.Tag as SheetBlockPlotLogic.BlockItem;
                    if (it == null) continue;
                    if (!string.Equals(it.HangMuc ?? "", hangMuc ?? "", StringComparison.OrdinalIgnoreCase)) continue;
                    try { row.Cells["Sel"].Value = value; } catch { }
                }
                UpdateSelectionInfo();
            }
            catch { }
        }

        private void ToggleHangMucCollapse(string hangMuc)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(hangMuc)) return;
                bool cur = false;
                _hmCollapsed.TryGetValue(hangMuc, out cur);
                _hmCollapsed[hangMuc] = !cur;
                ApplyCollapseState();
            }
            catch { }
        }

        private void ApplyCollapseState()
        {
            try
            {
                if (_grid == null) return;

                string currentHm = null;
                bool collapsed = false;

                foreach (DataGridViewRow row in _grid.Rows)
                {
                    string tag = Convert.ToString(row.Tag ?? "");
                    bool isHeader = (!string.IsNullOrWhiteSpace(tag) && tag.StartsWith("HM:", StringComparison.OrdinalIgnoreCase));
                    if (isHeader)
                    {
                        currentHm = tag.Substring(3);
                        collapsed = false;
                        if (!string.IsNullOrWhiteSpace(currentHm))
                            _hmCollapsed.TryGetValue(currentHm, out collapsed);
                        try { row.Cells["Stt"].Value = collapsed ? "+" : "-"; } catch { }
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(currentHm) && collapsed)
                        row.Visible = false;
                    else
                        row.Visible = true;
                }

                UpdateSelectionInfo();
            }
            catch { }
        }

        private void ExportCsv()
        {
            try
            {
                using (var sfd = new SaveFileDialog())
                {
                    sfd.Filter = "CSV (*.csv)|*.csv";
                    sfd.Title = "Xuất danh sách";
                    sfd.FileName = "SBP.csv";
                    if (sfd.ShowDialog(this) != DialogResult.OK) return;

                    var sb = new StringBuilder();
                    sb.AppendLine("STT,HẠNG MỤC,KÝ HIỆU BẢN VẼ,TÊN BẢN VẼ,TÊN FILE PDF");

                    foreach (DataGridViewRow row in _grid.Rows)
                    {
                        // Bỏ dòng header hạng mục
                        string tag = Convert.ToString(row.Tag ?? "");
                        if (!string.IsNullOrWhiteSpace(tag) && tag.StartsWith("HM:", StringComparison.OrdinalIgnoreCase)) continue;

                        var it = row.Tag as SheetBlockPlotLogic.BlockItem;
                        if (it == null) continue;

                        // STT theo đúng thứ tự đang hiển thị trên grid
                        string sttView = "";
                        try { sttView = Convert.ToString(row.Cells["Stt"].Value ?? ""); } catch { sttView = ""; }

                        sb.AppendLine(string.Join(",", new string[]
                        {
                            SheetBlockPlotLogic.Csv(sttView),
                            SheetBlockPlotLogic.Csv(it.HangMuc),
                            SheetBlockPlotLogic.Csv(it.KyHieu),
                            SheetBlockPlotLogic.Csv(it.TenBanVe),
                            SheetBlockPlotLogic.Csv(it.PdfName)
                        }));
                    }

                    File.WriteAllText(sfd.FileName, sb.ToString(), Encoding.UTF8);
                    MessageBox.Show(this, "Đã xuất: " + sfd.FileName, "SBP", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (System.Exception ex)
            {
                try { MessageBox.Show(this, "Lỗi xuất CSV: " + ex.Message, "SBP", MessageBoxButtons.OK, MessageBoxIcon.Error); } catch { }
            }
        }

        private void LoadPlotUiLists()
        {
            try
            {
                using (_doc.LockDocument())
                {
                    var psv = PlotSettingsValidator.Current;

                    // Build a temp PlotSettings to query available plotters/media/styles (giống dialog Plot)
                    using (var ps = new PlotSettings(false))
                    {
                        // Fix plotter như ban đầu: DWG To PDF.pc3
                        try { psv.SetPlotConfigurationName(ps, "DWG To PDF.pc3", null); } catch { }
                        try { psv.RefreshLists(ps); } catch { }

                        // Paper size list: chỉ hiện A0/A1/A2/A3
                        try
                        {
                            _cbPaper.Items.Clear();
                            _cbPaper.Items.Add("A0");
                            _cbPaper.Items.Add("A1");
                            _cbPaper.Items.Add("A2");
                            _cbPaper.Items.Add("A3");
                            _cbPaper.SelectedIndex = 3;
                        }
                        catch { }

                        // Plot style sheet list (CTB/STB)
                        try
                        {
                            var styles = psv.GetPlotStyleSheetList();
                            if (styles != null && styles.Count > 0)
                            {
                                _cbStyle.Items.Clear();
                                _cbStyle.Items.Add("None");
                                foreach (var s in styles) if (!string.IsNullOrWhiteSpace(s)) _cbStyle.Items.Add(s);

                                int idxMono = -1;
                                for (int i = 0; i < _cbStyle.Items.Count; i++)
                                {
                                    var s = Convert.ToString(_cbStyle.Items[i]);
                                    if (!string.IsNullOrWhiteSpace(s) && s.IndexOf("monochrome.ctb", StringComparison.OrdinalIgnoreCase) >= 0)
                                    { idxMono = i; break; }
                                }
                                _cbStyle.SelectedIndex = idxMono >= 0 ? idxMono : 0;
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        private string DefaultOutDir()
        {
            try
            {
                string dwg = _doc.Database.Filename;
                if (!string.IsNullOrWhiteSpace(dwg))
                    return Path.Combine(Path.GetDirectoryName(dwg), "PDF");
            }
            catch { }
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PDF");
        }

        private void RefreshList()
        {
            _items.Clear();
            _grid.Rows.Clear();
            // Treo layout khi nạp lại nhiều dòng: tránh grid tính lại layout sau từng dòng (chậm với danh sách dài).
            try { _grid.SuspendLayout(); } catch { }

            try
            {
                if (!string.IsNullOrWhiteSpace(_lineLayer))
                {
                    // Chế độ LINE: chỉ quét LINE theo layer đã học — KHÔNG quét block.
                    _items.AddRange(_logic.CollectLines(_lineLayer, _windowFilterHandles));
                }
                else
                {
                    // Chế độ BLOCK: chỉ quét block theo tên khung — KHÔNG quét line.
                    string target = (_txtBlockName.Text ?? "").Trim();
                    if (string.IsNullOrWhiteSpace(target)) target = "KHUNG_MT";
                    _items.AddRange(_logic.CollectBlocks(target, _windowFilterHandles));
                }
            }
            catch (System.Exception ex)
            {
                try { _ed.WriteMessage("\n[LỖI Search] " + ex.Message); } catch { }
            }

            ApplySortAndFill();

            try { _grid.ResumeLayout(); } catch { }
            UpdateSelectionInfo();
        }

        // Sắp xếp _items theo thứ tự đã chọn, tính lại tên PDF mặc định rồi nạp lại grid
        // (không quét lại bản vẽ — dùng cho cả Search sau khi quét và khi đổi dropdown sắp xếp).
        private void ApplySortAndFill()
        {
            SbpSortMode sortMode = GetSortMode();
            bool useBottomLeft = UseBottomLeftCorner();
            // Sort: block layout -> theo tên layout (natural), cùng layout thì theo vị trí;
            // block Model -> theo vị trí, với thứ tự vị trí y hệt KCS Plotter
            // (dropdown "Sắp xếp" + "Góc so sánh").
            try
            {
                var layoutItems = _items.Where(x => !IsModelLayout(x == null ? null : x.LayoutName)).ToList();
                var modelItems = _items.Where(x => IsModelLayout(x == null ? null : x.LayoutName)).ToList();

                var sortedLayouts = layoutItems
                    .OrderBy(x => x == null ? "" : (x.LayoutName ?? ""), new NaturalStringComparer())
                    .ToList();
                var finalItems = new List<SheetBlockPlotLogic.BlockItem>();
                string lastLayout = null;
                var group = new List<SheetBlockPlotLogic.BlockItem>();
                foreach (var it in sortedLayouts)
                {
                    string ln = it == null ? "" : (it.LayoutName ?? "");
                    if (lastLayout != null && !string.Equals(lastLayout, ln, StringComparison.OrdinalIgnoreCase))
                    {
                        finalItems.AddRange(SortByPosition(group, sortMode, useBottomLeft));
                        group.Clear();
                    }
                    lastLayout = ln;
                    group.Add(it);
                }
                if (group.Count > 0) finalItems.AddRange(SortByPosition(group, sortMode, useBottomLeft));

                finalItems.AddRange(SortByPosition(modelItems, sortMode, useBottomLeft));

                _items.Clear();
                _items.AddRange(finalItems);

                ApplyDefaultPdfNames();
            }
            catch { }

            // Hiển thị giống SSP: mỗi Hạng mục có 1 dòng header trước sheet đầu tiên của hạng mục đó.
            string lastHm = null;
            foreach (var it in _items)
            {
                string hm = it == null ? "" : (it.HangMuc ?? "");
                if (lastHm == null || !string.Equals(lastHm, hm, StringComparison.OrdinalIgnoreCase))
                {
                    // Header row: Sel + STT(+/-) + Hạng mục + Ký hiệu + Tên BV + Tên PDF
                    // (Tên hạng mục hiển thị ở cột HẠNG MỤC)
                    int hr = _grid.Rows.Add(false, "-", hm, "", "", "");
                    var hrow = _grid.Rows[hr];
                    hrow.Tag = "HM:" + hm;
                    try
                    {
                        hrow.DefaultCellStyle.BackColor = Color.FromArgb(234, 244, 238);
                        hrow.DefaultCellStyle.ForeColor = Color.FromArgb(20, 83, 45);
                        hrow.DefaultCellStyle.Font = new System.Drawing.Font(_grid.Font, FontStyle.Bold);
                        hrow.Cells["Stt"].Value = "-";
                        hrow.Cells["Sel"].Value = false;
                    }
                    catch { }
                    lastHm = hm;
                }

                // Dòng sheet: cho phép edit ATT
                int r = _grid.Rows.Add(true, "", it.HangMuc, it.KyHieu, it.TenBanVe, it.PdfName);
                var row = _grid.Rows[r];
                row.Tag = it;
            }

            ApplyCollapseState();

            // Đánh lại STT theo thứ tự đang hiển thị sau sort (bỏ qua header HM)
            try
            {
                int n = 0;
                foreach (DataGridViewRow row in _grid.Rows)
                {
                    string tag = Convert.ToString(row.Tag ?? "");
                    if (!string.IsNullOrWhiteSpace(tag) && tag.StartsWith("HM:", StringComparison.OrdinalIgnoreCase)) continue;
                    n++;
                    var item = row.Tag as SheetBlockPlotLogic.BlockItem;
                    if (item != null) item.Stt = n;
                    row.Cells["Stt"].Value = n.ToString();
                }
            }
            catch { }

        }

        // Đổi dropdown sắp xếp: sắp xếp lại danh sách HIỆN TẠI (không quét lại bản vẽ),
        // rồi nạp lại grid + STT + tên PDF mặc định như sau khi Search.
        private void ResSortCurrentList()
        {
            if (_items == null || _items.Count == 0) return;
            if (_grid == null) return;
            try { _grid.SuspendLayout(); } catch { }
            try { _grid.Rows.Clear(); } catch { }
            ApplySortAndFill();
            try { _grid.ResumeLayout(); } catch { }
            UpdateSelectionInfo();
        }

        // Kiểu duyệt theo dropdown "Sắp xếp" (y hệt 3 ô "Thứ tự in" của KCS Plotter);
        // mặc định (kể cả khi dropdown chưa tạo) = hàng ngang từ trên xuống dưới.
        private SbpSortMode GetSortMode()
        {
            try
            {
                switch (_cbSortOrder == null ? 0 : _cbSortOrder.SelectedIndex)
                {
                    case 1: return SbpSortMode.RowsBottomUp;
                    case 2: return SbpSortMode.Columns;
                    default: return SbpSortMode.RowsTopDown;
                }
            }
            catch { return SbpSortMode.RowsTopDown; }
        }

        // true = "Góc dưới - Bên trái" (mục 1 của dropdown "Góc so sánh");
        // false (mặc định) = "Góc trên - Bên trái": so vị trí khung theo mép trên.
        private bool UseBottomLeftCorner()
        {
            try { return _cbCompareCorner != null && _cbCompareCorner.SelectedIndex == 1; } catch { return false; }
        }

        private void ApplyDefaultPdfNames()
        {
            var usedNames = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _items.Count; i++)
            {
                var item = _items[i];
                if (item == null) continue;

                item.Stt = i + 1;
                string name = BuildDefaultPdfName(item, item.Stt);
                string baseName = Path.GetFileNameWithoutExtension(name);
                if (usedNames.TryGetValue(baseName, out int count))
                {
                    count++;
                    usedNames[baseName] = count;
                    name = SheetBlockPlotLogic.SanitizeFileName(baseName + "_" + count) + ".pdf";
                }
                else
                {
                    usedNames[baseName] = 1;
                }
                item.PdfName = name;
            }
        }

        private static string BuildDefaultPdfName(SheetBlockPlotLogic.BlockItem item, int stt)
        {
            if (item == null) return "";

            string baseName = (item.KyHieu ?? "").Trim();
            if (string.IsNullOrWhiteSpace(baseName))
            {
                string layoutName = (item.LayoutName ?? "").Trim();
                string location = string.Equals(layoutName, "Model", StringComparison.OrdinalIgnoreCase)
                    ? "_Model"
                    : string.IsNullOrWhiteSpace(layoutName) ? "_Layout" : "_" + layoutName;
                baseName = stt.ToString() + location;
            }

            return SheetBlockPlotLogic.SanitizeFileName(baseName) + ".pdf";
        }

        private static int ParseDisplayedStt(DataGridViewRow row)
        {
            try
            {
                int stt;
                if (row != null && int.TryParse(Convert.ToString(row.Cells["Stt"].Value ?? ""), out stt))
                    return stt;
            }
            catch { }
            return 0;
        }

        private void UpdateSelectionInfo()
        {
            try
            {
                if (_lblSelInfo == null) return;
                int total = 0;
                int selected = 0;
                if (_grid != null)
                {
                    foreach (DataGridViewRow row in _grid.Rows)
                    {
                        // bỏ dòng header HM
                        string tag = Convert.ToString(row.Tag ?? "");
                        if (!string.IsNullOrWhiteSpace(tag) && tag.StartsWith("HM:", StringComparison.OrdinalIgnoreCase)) continue;

                        total++;
                        bool s = false;
                        try { s = Convert.ToBoolean(row.Cells["Sel"].Value ?? false); } catch { s = false; }
                        if (s) selected++;
                    }
                }
                string noun = string.IsNullOrWhiteSpace(_lineLayer) ? "block khung tên." : "line khung.";
                _lblSelInfo.Text = "Đã chọn " + selected + "/" + total + " " + noun;
            }
            catch { }
        }

        private void PrintSelected()
        {
            // UI hiển thị A0/A1/A2/A3, nhưng khi plot phải dùng canonical media name ISO_full_bleed_...
            string paperKey = Convert.ToString(_cbPaper.SelectedItem ?? "A3");
            string paper = paperKey;
            try
            {
                if (_paperMediaMap != null && !string.IsNullOrWhiteSpace(paperKey))
                {
                    string canon;
                    if (_paperMediaMap.TryGetValue(paperKey, out canon) && !string.IsNullOrWhiteSpace(canon))
                        paper = canon;
                }
            }
            catch { }

            string styleSheet = Convert.ToString(_cbStyle == null ? "" : (_cbStyle.SelectedItem ?? ""));
            bool fit = true; // luôn fit

            string outDir = (_txtOutDir.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(outDir)) outDir = DefaultOutDir();
            Directory.CreateDirectory(outDir);

            // Lấy danh sách chọn
            var selected = new List<SheetBlockPlotLogic.BlockItem>();
            foreach (DataGridViewRow row in _grid.Rows)
            {
                // Bỏ dòng header hạng mục
                string tag = Convert.ToString(row.Tag ?? "");
                if (!string.IsNullOrWhiteSpace(tag) && tag.StartsWith("HM:", StringComparison.OrdinalIgnoreCase)) continue;

                bool sel = false;
                try { sel = Convert.ToBoolean(row.Cells["Sel"].Value ?? false); } catch { sel = false; }
                if (!sel) continue;

                var it = row.Tag as SheetBlockPlotLogic.BlockItem;
                if (it != null) selected.Add(it);
            }

            if (selected.Count == 0)
            {
                MessageBox.Show(this, "Bạn chưa chọn dòng nào.", "Sheet Block Manager and Printer", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (_chkCombinePdf.Checked)
            {
                string requestedName = (_txtCombinedPdfName.Text ?? "").Trim();
                string baseName = Path.GetFileNameWithoutExtension(requestedName);
                if (string.IsNullOrWhiteSpace(baseName)) baseName = "SBP_Combined";
                string combinedPdf = Path.Combine(outDir,
                    SheetBlockPlotLogic.SanitizeFileName(baseName) + ".pdf");
                string temporaryPdf = Path.Combine(outDir,
                    Path.GetFileNameWithoutExtension(combinedPdf) + "_" + Guid.NewGuid().ToString("N") + ".pdf");
                string temporaryDirectory = Path.Combine(Path.GetTempPath(), "CADtools_SBP_" + Guid.NewGuid().ToString("N"));
                _btnPrint.Enabled = false;
                _btnClose.Enabled = false;
                SetPrintProgress(0, "Chuẩn bị gộp " + selected.Count + " bản vẽ...");

                try
                {
                    Directory.CreateDirectory(temporaryDirectory);
                    var individualPdfs = new List<string>();
                    for (int index = 0; index < selected.Count; index++)
                    {
                        var item = selected[index];
                        string pagePdf = Path.Combine(temporaryDirectory, (index + 1).ToString("D4") + ".pdf");
                        SetPrintProgress(index * 90 / selected.Count,
                            "Đang in trang " + (index + 1) + "/" + selected.Count + ": " + item.PdfName);
                        _logic.PlotWindowToPdf(item.LayoutName, item.Window, item.RectLandscape,
                            pagePdf, paper, styleSheet, fit);
                        individualPdfs.Add(pagePdf);
                        SetPrintProgress((index + 1) * 90 / selected.Count,
                            "Đã in " + (index + 1) + "/" + selected.Count + " trang.");
                    }

                    SetPrintProgress(94, "Đang ghép " + selected.Count + " trang PDF...");
                    using (var mergedDocument = new PdfDocument())
                    {
                        foreach (string pagePdf in individualPdfs)
                        {
                            using (PdfDocument source = PdfReader.Open(pagePdf, PdfDocumentOpenMode.Import))
                            {
                                foreach (PdfPage page in source.Pages)
                                    mergedDocument.AddPage(page);
                            }
                        }
                        if (mergedDocument.PageCount == 0)
                            throw new InvalidDataException("Không có trang PDF hợp lệ để gộp.");
                        mergedDocument.Save(temporaryPdf);
                    }

                    if (File.Exists(combinedPdf)) File.Replace(temporaryPdf, combinedPdf, null);
                    else File.Move(temporaryPdf, combinedPdf);
                    SetPrintProgress(100, "Hoàn tất: " + Path.GetFileName(combinedPdf));
                    try { _ed.WriteMessage("\n[OK] PDF gộp " + Path.GetFileName(combinedPdf) + " - " + selected.Count + " trang"); } catch { }
                    MessageBox.Show(this,
                        "Đã gộp " + selected.Count + " bản vẽ vào một file PDF:\n" + combinedPdf,
                        "Sheet Block Manager and Printer", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                catch (System.Exception ex)
                {
                    SetPrintProgress(_printProgress.Value, "Lỗi khi in/gộp PDF: " + ex.Message);
                    try { if (File.Exists(temporaryPdf)) File.Delete(temporaryPdf); } catch { }
                    try { _ed.WriteMessage("\n[LỖI PDF gộp] " + ex.Message); } catch { }
                    MessageBox.Show(this, "Không thể tạo PDF gộp:\n" + ex.Message,
                        "Sheet Block Manager and Printer", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
                finally
                {
                    try { if (File.Exists(temporaryPdf)) File.Delete(temporaryPdf); } catch { }
                    try { if (Directory.Exists(temporaryDirectory)) Directory.Delete(temporaryDirectory, true); } catch { }
                    _btnPrint.Enabled = true;
                    _btnClose.Enabled = true;
                }
                return;
            }

            int ok = 0, fail = 0;
            _btnPrint.Enabled = false;
            _btnClose.Enabled = false;
            SetPrintProgress(0, "Bắt đầu in " + selected.Count + " PDF...");
            try
            {
                for (int index = 0; index < selected.Count; index++)
                {
                    var item = selected[index];
                    string pdf = Path.Combine(outDir, SheetBlockPlotLogic.SanitizeFileName(item.PdfName));
                    SetPrintProgress(index * 100 / selected.Count,
                        "Đang in " + (index + 1) + "/" + selected.Count + ": " + item.PdfName);
                    try
                    {
                        _logic.PlotWindowToPdf(item.LayoutName, item.Window, item.RectLandscape, pdf, paper, styleSheet, fit);
                        ok++;
                        try { _ed.WriteMessage("\n[OK] " + Path.GetFileName(pdf)); } catch { }
                    }
                    catch (System.Exception ex)
                    {
                        fail++;
                        try { _ed.WriteMessage("\n[LỖI] " + item.Handle + ": " + ex.Message); } catch { }
                    }
                    SetPrintProgress((index + 1) * 100 / selected.Count,
                        "Đã xử lý " + (index + 1) + "/" + selected.Count + " | Thành công: " + ok + " | Lỗi: " + fail);
                }

                SetPrintProgress(100, "Hoàn tất | Thành công: " + ok + " | Lỗi: " + fail);
                MessageBox.Show(this, "Hoàn thành.\nIn thành công: " + ok + "\nIn lỗi: " + fail, "Sheet Block Manager and Printer", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            finally
            {
                _btnPrint.Enabled = true;
                _btnClose.Enabled = true;
            }
            return;
        }

        private void SetPrintProgress(int percent, string status)
        {
            if (_printProgress == null || _printStatus == null || IsDisposed) return;
            _printProgress.Value = Math.Max(_printProgress.Minimum, Math.Min(_printProgress.Maximum, percent));
            _printStatus.Text = status ?? "";
            _printStatus.Refresh();
            _printProgress.Refresh();
        }

        // Nút "Chọn khung": ẩn form, cho người dùng pick 1 block khung tên HOẶC External Reference (xref),
        // rồi CHỈ điền tên vào ô "Block Khung Tên" — KHÔNG quét bản vẽ tại đây (quét toàn bộ rất chậm).
        // Danh sách chỉ được tìm lại khi người dùng nhấn nút Search.
        // KHÔNG dùng AddAllowedClass (tránh loại nhầm xref) — tự kiểm tra sau khi chọn.
        private void PickBlockName()
        {
            try
            {
                // Tạm ẩn cửa sổ tool để pick đối tượng trên bản vẽ; finally hiện lại.
                try { this.Hide(); } catch { }

                while (true)
                {
                    var peo = new PromptEntityOptions("\nChọn 1 block khung tên hoặc External Reference (xref): ");
                    peo.AllowNone = false;

                    var per = _ed.GetEntity(peo);
                    if (per.Status != PromptStatus.OK) return; // ESC / hủy

                    string name = null;
                    bool isBlockRef = false;

                    using (_doc.LockDocument())
                    using (var tr = _doc.Database.TransactionManager.StartTransaction())
                    {
                        // Cả block thường lẫn xref đều là BlockReference.
                        var br = tr.GetObject(per.ObjectId, OpenMode.ForRead) as BlockReference;
                        if (br != null)
                        {
                            isBlockRef = true;
                            var def = tr.GetObject(br.BlockTableRecord, OpenMode.ForRead) as BlockTableRecord;

                            // Lấy tên thật: block động lấy theo DynamicBlockTableRecord,
                            // còn lại lấy theo BlockTableRecord (đúng cho cả block thường & xref).
                            if (br.IsDynamicBlock)
                            {
                                var dbtr = tr.GetObject(br.DynamicBlockTableRecord, OpenMode.ForRead) as BlockTableRecord;
                                if (dbtr != null) name = dbtr.Name;
                            }
                            else if (def != null)
                            {
                                name = def.Name;
                            }
                            else
                            {
                                name = br.Name;
                            }
                        }
                        tr.Commit();
                    }

                    if (!isBlockRef)
                    {
                        try { _ed.WriteMessage("\nĐối tượng vừa chọn không phải Block/Xref. Hãy chọn lại (ESC để hủy)."); } catch { }
                        continue; // cho chọn lại
                    }

                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        // Nếu tên dạng "xref|block" thì lấy phần sau dấu |
                        int bar = name.LastIndexOf('|');
                        if (bar >= 0 && bar < name.Length - 1) name = name.Substring(bar + 1);

                        _txtBlockName.Text = name;
                        _blockName = name;

                        // Chọn khung = chuyển hẳn về chế độ BLOCK (tắt chế độ LINE nếu đang bật)
                        _lineLayer = null;
                        _sourcePicked = true;

                        // Chọn mới -> bỏ filter vùng cũ để lần Search sau quét toàn bộ theo tên mới
                        _windowFilterHandles = null;

                        // Xóa danh sách cũ (thuộc khung tên trước) để tránh in nhầm;
                        // danh sách mới chỉ có sau khi nhấn Search.
                        ClearListForRescan("Đã chọn khung '" + name + "' (chế độ Block). Nhấn Search để tìm.");
                        UpdateModeDisplay();
                    }
                    return;
                }
            }
            catch (System.Exception ex)
            {
                try { _ed.WriteMessage("\n[LỖI] Chọn block: " + ex.Message); } catch { }
            }
            finally
            {
                // Hiện lại cửa sổ tool sau khi pick (đã ẩn tạm lúc pick) + đưa focus về form.
                // KHÔNG RefreshList ở đây: quét danh sách là việc của nút Search.
                try { this.Show(); this.Activate(); } catch { }
            }
        }

        // Nhãn ở góc phải hàng 1: chế độ LINE -> hiện "Layer line: <tên layer>" để người dùng
        // luôn thấy layer đang dùng; chế độ Block -> để trống.
        private void UpdateModeDisplay()
        {
            try
            {
                if (_txtBlockName != null)
                    _txtBlockName.Text = !string.IsNullOrWhiteSpace(_lineLayer) ? _lineLayer : (_blockName ?? "");
                if (_cbFunction != null)
                    _cbFunction.SelectedIndex = string.IsNullOrWhiteSpace(_lineLayer) ? 0 : 1;
            }
            catch { }
        }

        // Nút "Chọn LINE": pick ĐÚNG 1 line chéo khung tên để HỌC LAYER của nó, rồi chuyển
        // hẳn sang chế độ LINE (loại trừ với chế độ Block): các lần Search sau đó chỉ quét
        // các LINE thuộc layer này, mỗi line coi như 1 khung tên (cửa sổ in = AABB 2 đầu line).
        // Giống "Chọn khung": chỉ đọc thông tin của 1 đối tượng mẫu, KHÔNG quét tại đây.
        private void PickLineLayer()
        {
            try
            {
                // Tạm ẩn cửa sổ tool để pick đối tượng trên bản vẽ; finally hiện lại.
                try { this.Hide(); } catch { }

                while (true)
                {
                    var peo = new PromptEntityOptions("\nChọn 1 line chéo của khung tên để lấy layer: ");
                    peo.AllowNone = false;

                    var per = _ed.GetEntity(peo);
                    if (per.Status != PromptStatus.OK) return; // ESC / hủy -> giữ nguyên chế độ hiện tại

                    string layer = null;
                    bool isLine = false;

                    using (_doc.LockDocument())
                    using (var tr = _doc.Database.TransactionManager.StartTransaction())
                    {
                        var line = tr.GetObject(per.ObjectId, OpenMode.ForRead) as Line;
                        if (line != null)
                        {
                            isLine = true;
                            layer = line.Layer;
                        }
                        tr.Commit();
                    }

                    if (!isLine)
                    {
                        try { _ed.WriteMessage("\nĐối tượng vừa chọn không phải LINE. Hãy chọn lại (ESC để hủy)."); } catch { }
                        continue; // cho chọn lại
                    }

                    if (!string.IsNullOrWhiteSpace(layer))
                    {
                        // Chuyển hẳn sang chế độ LINE + bỏ filter vùng cũ (đã đổi nguồn khung).
                        _lineLayer = layer.Trim();
                        _sourcePicked = true;
                        _windowFilterHandles = null;

                        // Xóa danh sách cũ để tránh in nhầm; danh sách line chỉ có sau khi nhấn Search.
                        ClearListForRescan("Chế độ LINE — layer '" + _lineLayer + "'. Nhấn Search để tìm line khung.");
                        UpdateModeDisplay();
                    }
                    return;
                }
            }
            catch (System.Exception ex)
            {
                try { _ed.WriteMessage("\n[LỖI] Chọn line: " + ex.Message); } catch { }
            }
            finally
            {
                try { this.Show(); this.Activate(); } catch { }
            }
        }

        // Nút "Chọn vùng in": chỉ ghi nhận tập handle trong vùng người dùng quét.
        // KHÔNG quét/tìm tại đây — nhấn Search mới tìm (có vùng: chỉ trong vùng; chưa chọn vùng: toàn bộ bản vẽ).
        private void FilterByWindow()
        {
            HashSet<string> picked = null;
            try
            {
                // Tạm ẩn cửa sổ tool để quét vùng trên bản vẽ; finally hiện lại.
                try { this.Hide(); } catch { }

                picked = _logic.PromptSelectBlockHandles(_ed);
            }
            finally
            {
                try { this.Show(); this.Activate(); } catch { }
            }

            if (picked != null && picked.Count > 0)
            {
                _windowFilterHandles = picked;

                // Chưa chọn nguồn khung nào trước đó (chưa bấm "Chọn khung"/"Chọn LINE"):
                // mặc định hiểu là chế độ LINE với layer mặc định, để lần Search sau
                // chỉ quét LINE khung trên layer đó trong vùng vừa chọn.
                if (!_sourcePicked && string.IsNullOrWhiteSpace(_lineLayer))
                {
                    _lineLayer = DefaultLineLayer;
                    _sourcePicked = true;
                    UpdateModeDisplay();
                    ClearListForRescan("Đã chọn vùng (" + picked.Count + " đối tượng). Mặc định LINE layer '" + DefaultLineLayer + "'. Nhấn Search để tìm trong vùng.");
                }
                else
                {
                    // Xóa danh sách cũ (không còn đúng với vùng lọc mới); nhấn Search để tìm lại trong vùng.
                    ClearListForRescan("Đã chọn vùng (" + picked.Count + " đối tượng). Nhấn Search để tìm trong vùng.");
                }
            }
            else
            {
                // ESC hoặc vùng chọn không có block nào: giữ nguyên bộ lọc và danh sách hiện tại,
                // không quét lại (trước đây nhánh này cũng kích hoạt quét toàn bộ -> gây lag).
                try { _ed.WriteMessage("\n[SBP] Đã hủy chọn vùng — giữ nguyên bộ lọc và danh sách hiện tại."); } catch { }
            }
        }

        // Xóa danh sách hiện tại sau khi đổi khung tên / vùng lọc.
        // Danh sách mới chỉ xuất hiện khi người dùng nhấn Search.
        private void ClearListForRescan(string status)
        {
            _items.Clear();
            _grid.Rows.Clear();
            UpdateSelectionInfo();
            try { _printStatus.Text = status ?? ""; } catch { }
        }

        // ===== Giao dien VietconSoft (VC1) - dong bo voi SSP (PlotNamingForm) =====
        private static readonly Color VcPrimary = Color.FromArgb(33, 115, 70);
        private static readonly Color VcBorder = Color.FromArgb(229, 231, 235);
        private static readonly Color VcText = Color.FromArgb(17, 24, 39);
        private static readonly Color VcLabel = Color.FromArgb(31, 41, 55);
        private static readonly Color VcMuted = Color.FromArgb(107, 114, 128);

        private CardPanel MakeCard(string caption)
        {
            var card = new CardPanel { Dock = DockStyle.Fill, Size = new Size(602, 196) };
            var cap = new Label { Text = caption, Left = 14, Top = 6, AutoSize = true, UseMnemonic = false, Font = new System.Drawing.Font("Segoe UI", 11f, FontStyle.Bold), ForeColor = VcText };
            card.Controls.Add(cap);
            var div = new Panel { Left = 14, Top = 27, Width = 574, Height = 1, BackColor = VcBorder, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            card.Controls.Add(div);
            return card;
        }

        private static Label FieldLabel(string text, int left, int top, int width)
        {
            return new Label { Text = text, Left = left, Top = top, AutoSize = true, Font = new System.Drawing.Font("Segoe UI", 9f, FontStyle.Bold), ForeColor = VcLabel };
        }

        private static void StylePrimary(Button b)
        {
            b.BackColor = VcPrimary;
            b.ForeColor = Color.White;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.Font = new System.Drawing.Font("Segoe UI", 9.75f, FontStyle.Bold);
            b.UseVisualStyleBackColor = false;
        }

        private static void StyleSecondary(Button b)
        {
            b.BackColor = Color.White;
            b.ForeColor = VcPrimary;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = VcPrimary;
            b.FlatAppearance.BorderSize = 1;
            b.UseVisualStyleBackColor = false;
        }

        private void PlaceBtn(Control parent, Button b, int left, int top, int width)
        {
            b.Left = left; b.Top = top; b.Width = width; b.Height = 28;
            b.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            StyleSecondary(b);
            parent.Controls.Add(b);
        }

        private class CardPanel : Panel
        {
            public CardPanel() { DoubleBuffered = true; ResizeRedraw = true; BackColor = Color.White; }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                using (var path = RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), 10))
                using (var pen = new Pen(Color.FromArgb(229, 231, 235)))
                    e.Graphics.DrawPath(pen, path);
            }

            protected override void OnResize(EventArgs e)
            {
                base.OnResize(e);
                using (var path = RoundedRect(new Rectangle(0, 0, Width, Height), 10))
                {
                    var old = Region;
                    Region = new System.Drawing.Region(path);
                    if (old != null) old.Dispose();
                }
            }

            private static System.Drawing.Drawing2D.GraphicsPath RoundedRect(Rectangle r, int rad)
            {
                var p = new System.Drawing.Drawing2D.GraphicsPath();
                int d = rad * 2;
                p.AddArc(r.X, r.Y, d, d, 180, 90);
                p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
                p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
                p.CloseFigure();
                return p;
            }
        }

        // Nut bo goc (Button WinForms mac dinh vuong) - tu ve nen/vien/chu, hover/nhan doi mau nhe
        private class RoundedButton : Button
        {
            private bool _hover, _pressed;
            public int Radius { get; set; } = 6;

            public RoundedButton()
            {
                FlatStyle = FlatStyle.Flat;
                FlatAppearance.BorderSize = 0;
                DoubleBuffered = true;
                ResizeRedraw = true;
            }

            protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); _hover = true; Invalidate(); }
            protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = false; _pressed = false; Invalidate(); }
            protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); _pressed = true; Invalidate(); }
            protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _pressed = false; Invalidate(); }
            protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }

            protected override void OnResize(EventArgs e)
            {
                base.OnResize(e);
                using (var path = RoundedRect(new Rectangle(0, 0, Width, Height), Radius))
                {
                    var old = Region;
                    Region = new System.Drawing.Region(path);
                    if (old != null) old.Dispose();
                }
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics;
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                Color bg = BackColor;
                Color border = FlatAppearance.BorderColor;
                if (!Enabled) bg = Color.FromArgb(241, 242, 244);
                else if (_pressed) bg = Shade(bg, 0.88f);
                else if (_hover) bg = HoverShade(bg);
                using (var path = RoundedRect(new Rectangle(0, 0, Width - 1, Height - 1), Radius))
                using (var brush = new SolidBrush(bg))
                using (var pen = new Pen(border))
                {
                    g.FillPath(brush, path);
                    if (border != Color.Empty) g.DrawPath(pen, path);
                }
                TextRenderer.DrawText(g, Text, Font, ClientRectangle,
                    Enabled ? ForeColor : Color.FromArgb(156, 163, 175),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
                if (Focused) ControlPaint.DrawFocusRectangle(g, Rectangle.Inflate(ClientRectangle, -4, -4));
            }

            private static Color HoverShade(Color c)
            {
                // Nut trang (phu) -> xanh la rat nhat; nut mau (primary) -> dam hon 8%
                if (c.R > 240 && c.G > 240 && c.B > 240) return Color.FromArgb(234, 244, 238);
                return Shade(c, 0.92f);
            }

            private static Color Shade(Color c, float f)
            {
                return Color.FromArgb(
                    Math.Min(255, (int)(c.R * f)),
                    Math.Min(255, (int)(c.G * f)),
                    Math.Min(255, (int)(c.B * f)));
            }

            private static System.Drawing.Drawing2D.GraphicsPath RoundedRect(Rectangle r, int rad)
            {
                var p = new System.Drawing.Drawing2D.GraphicsPath();
                int d = rad * 2;
                p.AddArc(r.X, r.Y, d, d, 180, 90);
                p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
                p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
                p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
                p.CloseFigure();
                return p;
            }
        }
    }
}