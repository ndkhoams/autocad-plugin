using CADtools;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using System.Windows.Forms.VisualStyles;
using PlotSettings = Autodesk.AutoCAD.DatabaseServices.PlotSettings;
using PlotSettingsValidator = Autodesk.AutoCAD.DatabaseServices.PlotSettingsValidator;

namespace CADtools
{
    // Form GOP duy nhat: vua dat ten & in PDF theo Sheet Set, vua sua & luu nguoc Sheet Set (.dst),
    // vua xuat Excel — tat ca trong 1 cua so (khong con tach thanh 2 form rieng).
    public class PlotNamingForm : Form
    {
        public enum SsmAction { None, Print, PrintWithOptions, Save }

        private readonly System.Collections.Generic.List<SheetInfo> _sheets;
        private readonly System.Collections.Generic.List<string> _customKeys;
        private static readonly string[] _whitelist = { "SHT", "CONT" };

        // DST picker (NEW)
        private TextBox txtDstPath;
        private Button btnDstBrowse;
        public bool DstChanged { get; private set; }
        public string DstPath { get { return txtDstPath == null ? "" : txtDstPath.Text.Trim(); } }

        private TextBox txtTemplate, txtOutDir;
        private ComboBox cbField;
        private Button btnAddField;
        private CheckBox chkMerged;
        private CheckBox chkFullColumns;
        private DataGridView dgv;
        private Button btnBrowse, btnPrint, btnPrintOptions, btnSave, btnExport, btnCancel, btnAll, btnNone, btnDelete, btnCopyPageSetup;
        private CheckBox chkCollapseSubsets;
        private CardPanel card1, card2;
        private bool _syncingSubsetToggle = false;
        private ComboBox cbPaper, cbStyle;
        private Label lblSelInfo;
        private readonly HashSet<SheetInfo> _excluded = new HashSet<SheetInfo>();
        private readonly Dictionary<string, bool> _dwgExistsCache =
            new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        // Subset collapse state (true = collapsed)
        private readonly Dictionary<string, bool> _subsetCollapsed = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        private int _lastCheckRow = -1;
        private bool _shiftDown = false;
        private bool _bulk = false;

        public SsmAction Action { get; private set; }
        public string Template { get { return txtTemplate.Text; } set { if (txtTemplate != null) txtTemplate.Text = value ?? ""; } }
        public string OutputDir { get { return txtOutDir.Text; } set { if (txtOutDir != null) txtOutDir.Text = value ?? ""; } }
        public bool Merged { get { return chkMerged.Checked; } set { if (chkMerged != null) chkMerged.Checked = value; } }
        public string PaperMedia
        {
            get
            {
                switch (Convert.ToString(cbPaper == null ? null : cbPaper.SelectedItem))
                {
                    case "A0": return "ISO_full_bleed_A0_(1189.00_x_841.00_MM)";
                    case "A1": return "ISO_full_bleed_A1_(841.00_x_594.00_MM)";
                    case "A2": return "ISO_full_bleed_A2_(594.00_x_420.00_MM)";
                    default: return "ISO_full_bleed_A3_(420.00_x_297.00_MM)";
                }
            }
        }
        public string PlotStyle { get { return Convert.ToString(cbStyle == null ? null : cbStyle.SelectedItem); } }
        public System.Collections.Generic.List<SheetInfo> DeletedSheets { get; } = new System.Collections.Generic.List<SheetInfo>();
        public System.Collections.Generic.List<SheetInfo> SelectedSheets
        {
            get
            {
                var list = new System.Collections.Generic.List<SheetInfo>();
                foreach (var s in _sheets) if (!_excluded.Contains(s)) list.Add(s);
                return list;
            }
        }

        public PlotNamingForm(System.Collections.Generic.List<SheetInfo> sheets, string defaultDir, string currentDstPath)
        {
            _sheets = sheets ?? new System.Collections.Generic.List<SheetInfo>();
            _customKeys = _sheets.SelectMany(s => s.Custom.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(k => _whitelist.Any(w => string.Equals(w, k, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(k => Array.FindIndex(_whitelist, w => string.Equals(w, k, StringComparison.OrdinalIgnoreCase)))
            .ToList();

            Text = "Sheet Set Manager and Printer - Build"
                + UpdateCommands.BuildTimeLocal.ToString("yyyyMMdd-HHmmss") + " ©KhoaND";
            ClientSize = new Size(1460, 800); StartPosition = FormStartPosition.CenterParent;
            Font = new Font("Segoe UI", 9.75f);
            MinimumSize = new Size(1460, 640);
            Padding = new Padding(6);
            BackColor = Color.FromArgb(250, 250, 250);

            // ===== Card 1: Sheet Set & ten file PDF =====
            card1 = MakeCard(16, 10, 712, 180, "1. Sheet Set & tên file PDF", AnchorStyles.Top | AnchorStyles.Left, true);
            card1.Controls.Add(FieldLabel("Tệp Sheet Set (.dst)", 14, 31, 300));
            txtDstPath = new TextBox
            {
                Left = 14, Top = 62, Width = 612, Height = 25,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                BorderStyle = BorderStyle.FixedSingle,
                ReadOnly = true,
                Text = currentDstPath ?? ""
            };
            card1.Controls.Add(txtDstPath);
            btnDstBrowse = new RoundedButton { Text = "...", Left = 634, Top = 61, Width = 48, Height = 27, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            StyleSecondary(btnDstBrowse);
            btnDstBrowse.Click += (s, e) =>
            {
                using (var dlg = new OpenFileDialog())
                {
                    dlg.Filter = "Sheet Set (*.dst)|*.dst";
                    dlg.Title = "Chọn file Sheet Set (.dst)";
                    dlg.Multiselect = false;
                    if (dlg.ShowDialog(this) != DialogResult.OK) return;

                    txtDstPath.Text = dlg.FileName;
                    DstChanged = true;
                    Action = SsmAction.None;
                    DialogResult = DialogResult.OK;
                    Close(); // MODELESS: DialogResult khong tu dong dong form
                }
            };
            card1.Controls.Add(btnDstBrowse);

            card1.Controls.Add(FieldLabel("Tên file PDF", 14, 94, 300));
            txtTemplate = new TextBox
            {
                Left = 14, Top = 127, Width = 454, Height = 25,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                BorderStyle = BorderStyle.FixedSingle,
                Text = "$(SheetNumber)-Sht$(SHT)-($(Revision))"
            };
            txtTemplate.TextChanged += (s, e) => UpdateAllPreviews();
            card1.Controls.Add(txtTemplate);

            // Add Field dang dropdown + nut Add cung hang Ten file PDF: chon field roi bam Add de chen $(Field) vao ten file PDF
            var lblAdd = FieldLabel("Add Field:", 476, 94, 170); lblAdd.Anchor = AnchorStyles.Top | AnchorStyles.Right; card1.Controls.Add(lblAdd);
            cbField = new ComboBox { Left = 476, Top = 127, Width = 150, Height = 25, DropDownStyle = ComboBoxStyle.DropDownList, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            BuildFieldList();
            card1.Controls.Add(cbField);
            btnAddField = new RoundedButton { Text = "Add", Left = 634, Top = 126, Width = 48, Height = 27, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            StyleSecondary(btnAddField);
            btnAddField.Click += (s, e) => InsertFieldToken();
            card1.Controls.Add(btnAddField);

            // ===== Card 2: Xuat PDF =====
            card2 = MakeCard(736, 10, 708, 180, "2. Xuất PDF", AnchorStyles.Top | AnchorStyles.Left, true);
            chkMerged = new CheckBox { Text = "Gộp tất cả vào 1 file PDF", Left = 420, Top = 8, Width = 274, Height = 20, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            chkMerged.CheckedChanged += (s, e) => UpdateAllPreviews();
            card2.Controls.Add(chkMerged);

            card2.Controls.Add(FieldLabel("Thư mục lưu PDF", 14, 31, 300));
            txtOutDir = new TextBox
            {
                Left = 14, Top = 62, Width = 612, Height = 25,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                BorderStyle = BorderStyle.FixedSingle,
                Text = defaultDir ?? ""
            };
            txtOutDir.TextChanged += (s, e) => UpdateAllPreviews();
            card2.Controls.Add(txtOutDir);
            btnBrowse = new RoundedButton { Text = "...", Left = 634, Top = 61, Width = 48, Height = 27, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            StyleSecondary(btnBrowse);
            btnBrowse.Click += (s, e) =>
            {
                // Hộp chọn thư mục thật (FolderPicker): mở tới đâu bấm nút chọn
                // là lấy đúng thư mục đó, kể cả Desktop — không còn mẹo tên file giả.
                string picked = FolderPicker.PickFolder(this, "Chọn thư mục lưu PDF", txtOutDir.Text);
                if (!string.IsNullOrEmpty(picked)) txtOutDir.Text = picked;
            };
            card2.Controls.Add(btnBrowse);

            var lblPaper = FieldLabel("Khổ giấy", 238, 94, 80); lblPaper.Anchor = AnchorStyles.Top | AnchorStyles.Right; card2.Controls.Add(lblPaper);
            cbPaper = new ComboBox { Left = 238, Top = 127, Width = 70, Height = 25, DropDownStyle = ComboBoxStyle.DropDownList, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            cbPaper.Items.AddRange(new object[] { "A0", "A1", "A2", "A3" });
            cbPaper.SelectedItem = "A3";
            card2.Controls.Add(cbPaper);
            var lblStyle = FieldLabel("Nét in", 316, 94, 150); lblStyle.Anchor = AnchorStyles.Top | AnchorStyles.Right; card2.Controls.Add(lblStyle);
            cbStyle = new ComboBox { Left = 316, Top = 127, Width = 166, DropDownWidth = 280, Height = 25, DropDownStyle = ComboBoxStyle.DropDownList, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            LoadPlotStyles();
            card2.Controls.Add(cbStyle);

            // Hai cum in TACH RO: [Publish to PDF] | [Kho giay + Net in + In PDF tuy chon].
            // Hai nut in van NGANG NHAU: cung kich thuoc, cung style primary xanh la.
            var sepPrint = new Panel { Left = 222, Top = 94, Width = 1, Height = 60, BackColor = VcBorder, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            card2.Controls.Add(sepPrint);
            btnPrint = new RoundedButton { Text = "Publish to PDF", Left = 14, Top = 125, Width = 192, Height = 29 };
            StylePrimary(btnPrint);
            btnPrint.Click += (s, e) => { CommitAll(); Action = SsmAction.Print; DialogResult = DialogResult.OK; Close(); }; // MODELESS: DialogResult khong tu dong dong form, phai Close() thi lenh in moi chay
            card2.Controls.Add(btnPrint);
            btnPrintOptions = new RoundedButton { Text = "In PDF tùy chọn", Left = 490, Top = 125, Width = 192, Height = 29, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            StylePrimary(btnPrintOptions);
            btnPrintOptions.Click += (s, e) => { CommitAll(); Action = SsmAction.PrintWithOptions; DialogResult = DialogResult.OK; Close(); }; // MODELESS: nhu nut Publish to PDF
            card2.Controls.Add(btnPrintOptions);

            var lblHint = new Label
            {
                Text = "Publish to PDF: Xuất PDF theo định dạng sẵn của Sheetset; In PDF tùy chọn: Xuất PDF theo khổ giấy và nét in tùy chọn khác",
                Left = 14,
                Top = 160,
                Width = 668,
                Height = 16,
                Font = new Font("Segoe UI", 8.5f),
                ForeColor = VcMuted,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            card2.Controls.Add(lblHint);



            // ===== Card 3: Danh sach sheet =====
            var card3 = MakeCard(16, 198, 1428, 546, "3. Danh sách sheet", AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right, false);
            // Tick hien day du cot / bo tick = ban rut gon (an Rev, Rev Date, Issue Purpose, SHT, CONT).
            // Lua chon duoc nho qua cac lan chay SSP (%AppData%\CADtools\SSP_FullColumns.txt).
            chkFullColumns = new CheckBox { Text = "Hiện đầy đủ cột", Left = 230, Top = 9, AutoSize = true, Checked = LoadFullColumnsPref() };
            chkFullColumns.CheckedChanged += (s, e) => { ApplyColumnVisibility(); SaveFullColumnsPref(chkFullColumns.Checked); };
            card3.Controls.Add(chkFullColumns);
            // Tick thu gon toan bo subset (tick = thu gon het, bo tick = bung het), nhu tick Hien day du cot.
            chkCollapseSubsets = new CheckBox { Text = "Thu gọn tất cả subset", Left = chkFullColumns.Right + 8, Top = 9, AutoSize = true };
            chkCollapseSubsets.CheckedChanged += (s, e) => { if (!_syncingSubsetToggle) ToggleAllSubsets(chkCollapseSubsets.Checked); };
            card3.Controls.Add(chkCollapseSubsets);
            SyncSubsetToggle();
            // Sao chep Page Setup: sheet mau = dong dang highlight, dich = cac sheet da tick.
            btnCopyPageSetup = new RoundedButton { Text = "Sao chép Page Setup", Left = 1050, Top = 5, Width = 200, Height = 28, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            StyleSecondary(btnCopyPageSetup);
            btnCopyPageSetup.Click += (s, e) => CopyPageSetupFromCurrentRow();
            card3.Controls.Add(btnCopyPageSetup);
            btnDelete = new RoundedButton { Text = "Xóa sheet đã chọn", Left = 1258, Top = 5, Width = 156, Height = 28, Anchor = AnchorStyles.Top | AnchorStyles.Right };
            StyleSecondary(btnDelete);
            btnDelete.Click += (s, e) => DeleteCheckedSheets();
            card3.Controls.Add(btnDelete);
            FitButton(btnCopyPageSetup); FitButton(btnDelete);
            btnDelete.Left = 1414 - btnDelete.Width;
            btnCopyPageSetup.Left = btnDelete.Left - 8 - btnCopyPageSetup.Width;
            var div3 = new Panel { Left = 14, Top = 36, Width = 1400, Height = 1, BackColor = VcBorder, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
            card3.Controls.Add(div3);
            dgv = new DataGridView
            {
                Left = 14,
                Top = 42,
                Width = 1400,
                Height = 522,
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                AllowUserToAddRows = false,
                ReadOnly = false,
                RowHeadersVisible = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
                SelectionMode = DataGridViewSelectionMode.CellSelect,
                BorderStyle = BorderStyle.None,
                BackgroundColor = Color.White,
                GridColor = VcBorder,
                CellBorderStyle = DataGridViewCellBorderStyle.Single,
                EnableHeadersVisualStyles = false
            };
            dgv.RowTemplate.Height = 28;
            dgv.ColumnHeadersHeight = 34;
            dgv.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            dgv.DefaultCellStyle.Padding = new Padding(4, 2, 4, 2);
            dgv.DefaultCellStyle.BackColor = Color.White;
            dgv.DefaultCellStyle.ForeColor = VcText;
            dgv.DefaultCellStyle.SelectionBackColor = Color.FromArgb(220, 238, 227);
            dgv.DefaultCellStyle.SelectionForeColor = VcText;
            dgv.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(252, 252, 253);
            dgv.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(249, 250, 251);
            dgv.ColumnHeadersDefaultCellStyle.ForeColor = Color.FromArgb(55, 65, 81);
            dgv.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI", 9.75f, FontStyle.Bold);
            dgv.ColumnHeadersDefaultCellStyle.SelectionBackColor = Color.FromArgb(249, 250, 251);

            var colSel = new DataGridViewCheckBoxColumn { Name = "Sel", HeaderText = "In", Width = 40, FillWeight = 40, SortMode = DataGridViewColumnSortMode.NotSortable };
            dgv.Columns.Add(colSel);
            AddCol("STT", "STT", 50, true);
            AddCol("Number", "Sheet Number", 200, false);
            AddCol("Title", "Sheet Title", 300, false);
            AddCol("Rev", "Rev", 50, false);
            AddCol("RevDate", "Rev Date", 80, false);
            AddCol("Purpose", "Issue Purpose", 200, false);
            // SUBSET: không dùng cột riêng. Thay vào đó chèn 1 dòng tiêu đề trước sheet đầu tiên của mỗi subset.
            // (dòng tiêu đề sẽ hiển thị ở cột "Sheet Title")
            // 2 cột SHT/CONT đứng trước Layout Name
            AddCol("cust::SHT", "SHT", 50, false);
            AddCol("cust::CONT", "CONT", 50, false);
            AddCol("LayoutName", "Layout Name", 250, false);
            AddCol("DwgPath", "DWG Path", 100, false);
            // Nút duyệt DWG theo từng sheet
            dgv.Columns.Add(new DataGridViewButtonColumn
            {
                Name = "DwgBrowse",
                HeaderText = "",
                Text = "...",
                UseColumnTextForButtonValue = true,
                Width = 36,
                FillWeight = 36,
                SortMode = DataGridViewColumnSortMode.NotSortable
            });
            // Tránh trùng cột SHT/CONT (đã add phía trên)
            foreach (var k in _customKeys)
            {
                if (string.Equals(k, "SHT", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(k, "CONT", StringComparison.OrdinalIgnoreCase)) continue;
                AddCol("cust::" + k, k, 80, false);
            }
            AddCol("File", "Tên file PDF", 300, true);

            dgv.Columns["STT"].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
            dgv.Columns["STT"].DefaultCellStyle.BackColor = Color.FromArgb(249, 250, 251);
            dgv.Columns["Rev"].DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;

            dgv.CurrentCellDirtyStateChanged += (s, e) => { if (dgv.IsCurrentCellDirty) dgv.CommitEdit(DataGridViewDataErrorContexts.Commit); };
            dgv.CellMouseDown += (s, e) => { if (e.RowIndex >= 0 && e.ColumnIndex == 0) _shiftDown = (Control.ModifierKeys & Keys.Shift) == Keys.Shift; };

            // Tô đỏ DWG path nếu SSM không tìm thấy file DWG
            dgv.CellFormatting += (s, e) =>
            {
                try
                {
                    if (e.RowIndex < 0) return;
                    if (dgv.Columns[e.ColumnIndex].Name != "DwgPath") return;

                    string p = e.Value == null ? "" : e.Value.ToString();
                    if (string.IsNullOrWhiteSpace(p)) return;

                    bool ok;
                    if (!_dwgExistsCache.TryGetValue(p, out ok))
                    {
                        ok = File.Exists(p);
                        _dwgExistsCache[p] = ok;
                    }
                    e.CellStyle.ForeColor = ok ? dgv.DefaultCellStyle.ForeColor : Color.Red;
                }
                catch { }
            };

            // Header row (subset):
            // 1) Checkbox "In" ở header để chọn/bỏ toàn bộ sheet trong subset
            // 2) Ẩn nút "..." chọn DWG
            // 3) Hiển thị nút +/- ở cột STT để thu gọn/bung sheet của subset (như SSM)
            // 4) Hiển thị tên subset ở cột "Sheet Number"
            dgv.CellPainting += (s, e) =>
            {
                try
                {
                    if (e.RowIndex < 0 || e.ColumnIndex < 0) return;
                    var row = dgv.Rows[e.RowIndex];
                    bool isHeader = (row != null && row.Tag is string && ((string)row.Tag).StartsWith("__SUBSET__", StringComparison.Ordinal));
                    if (!isHeader) return;

                    string subsetKey = "";
                    try { subsetKey = ((string)row.Tag).Substring("__SUBSET__".Length); } catch { subsetKey = ""; }

                    string col = dgv.Columns[e.ColumnIndex].Name;

                    // (1) Checkbox cột In ở header: chọn/bỏ toàn bộ sheet trong subset
                    if (col == "Sel")
                    {
                        Rectangle r = e.CellBounds;

                        bool selRow = false;
                        try { selRow = row.Selected; } catch { }
                        Color back = selRow ? dgv.DefaultCellStyle.SelectionBackColor : row.DefaultCellStyle.BackColor;

                        using (var b = new SolidBrush(back)) e.Graphics.FillRectangle(b, r);

                        bool hasAny = false;
                        bool allChecked = true;

                        try
                        {
                            string subset = subsetKey ?? "";
                            foreach (var sh in _sheets)
                            {
                                if (sh == null) continue;
                                string sp = (sh.SubsetPath ?? "").Trim();
                                if (!string.Equals(sp, subset, StringComparison.OrdinalIgnoreCase)) continue;
                                hasAny = true;
                                if (_excluded.Contains(sh)) { allChecked = false; break; }
                            }
                        }
                        catch { allChecked = false; }

                        var st = (hasAny && allChecked) ? CheckBoxState.CheckedNormal : CheckBoxState.UncheckedNormal;
                        Size sz = CheckBoxRenderer.GetGlyphSize(e.Graphics, st);
                        Point pt = new Point(r.X + (r.Width - sz.Width) / 2, r.Y + (r.Height - sz.Height) / 2);
                        CheckBoxRenderer.DrawCheckBox(e.Graphics, pt, st);

                        e.Handled = true;
                        return;
                    }

                    // (2) Ẩn nút "..." cột duyệt DWG ở header
                    if (col == "DwgBrowse")
                    {
                        e.PaintBackground(e.ClipBounds, true);
                        e.Handled = true;
                        return;
                    }

                    // (3) Vẽ lại cell "Sheet Number" để đảm bảo luôn hiện chữ (kể cả khi selected)
                    if (col == "Number")
                    {
                        Rectangle r = e.CellBounds;

                        // Nếu dòng header đang được chọn, dùng màu selection để không bị "mất chữ"
                        bool sel = false;
                        try { sel = row.Selected; } catch { }
                        Color back = sel ? dgv.DefaultCellStyle.SelectionBackColor : row.DefaultCellStyle.BackColor;
                        Color fore = sel ? dgv.DefaultCellStyle.SelectionForeColor : row.DefaultCellStyle.ForeColor;

                        using (var b = new SolidBrush(back))
                        using (var p = new Pen(dgv.GridColor))
                        {
                            e.Graphics.FillRectangle(b, r);
                            e.Graphics.DrawRectangle(p, new Rectangle(r.X, r.Y, r.Width - 1, r.Height - 1));
                        }

                        string subsetName = "";
                        try { subsetName = Convert.ToString(row.Cells["Number"].Value ?? ""); } catch { }
                        subsetName = (subsetName ?? "").Trim();

                        TextRenderer.DrawText(
                        e.Graphics,
                        subsetName,
                        row.DefaultCellStyle.Font ?? dgv.Font,
                        new Rectangle(r.X + 6, r.Y, r.Width - 10, r.Height),
                        fore,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

                        e.Handled = true;
                        return;
                    }

                    // Nút +/- ở cột STT để thu gọn/bung subset
                    if (col == "STT")
                    {
                        Rectangle r = e.CellBounds;

                        bool sel = false;
                        try { sel = row.Selected; } catch { }
                        Color back = sel ? dgv.DefaultCellStyle.SelectionBackColor : row.DefaultCellStyle.BackColor;
                        Color fore = sel ? dgv.DefaultCellStyle.SelectionForeColor : row.DefaultCellStyle.ForeColor;

                        using (var b = new SolidBrush(back)) e.Graphics.FillRectangle(b, r);

                        bool collapsed = false;
                        try { collapsed = _subsetCollapsed.ContainsKey(subsetKey) && _subsetCollapsed[subsetKey]; } catch { collapsed = false; }
                        string sign = collapsed ? "+" : "-";

                        TextRenderer.DrawText(
                        e.Graphics,
                        sign,
                        row.DefaultCellStyle.Font ?? dgv.Font,
                        new Rectangle(r.X, r.Y, r.Width, r.Height),
                        fore,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

                        e.Handled = true;
                        return;
                    }

                    // Chặn cell Title của header tự vẽ chữ (nếu không sẽ bị trùng text subset)
                    if (col == "Title")
                    {
                        // Bỏ đường kẻ dọc giữa Number|Title
                        try { e.AdvancedBorderStyle.Left = DataGridViewAdvancedCellBorderStyle.None; } catch { }
                        e.PaintBackground(e.ClipBounds, true);
                        e.Handled = true;
                        return;
                    }
                }
                catch { }
            };

            // Click vào ô STT của header row để thu gọn/bung subset
            // (CellContentClick thường chỉ bắn cho checkbox/button; ô text dùng CellClick)
            dgv.CellClick += (s, e) =>
            {
                if (e.RowIndex < 0 || e.ColumnIndex < 0) return;

                // Click checkbox "In" ở header row -> chọn/bỏ toàn bộ sheet trong subset
                if (dgv.Columns[e.ColumnIndex].Name == "Sel")
                {
                    var r0 = dgv.Rows[e.RowIndex];
                    if (r0 != null && r0.Tag is string && ((string)r0.Tag).StartsWith("__SUBSET__", StringComparison.Ordinal))
                    {
                        string sk0 = "";
                        try { sk0 = ((string)r0.Tag).Substring("__SUBSET__".Length); } catch { sk0 = ""; }
                        string subset = (sk0 ?? "").Trim();

                        bool hasAny = false;
                        bool allChecked = true;
                        foreach (var sh in _sheets)
                        {
                            if (sh == null) continue;
                            string sp = (sh.SubsetPath ?? "").Trim();
                            if (!string.Equals(sp, subset, StringComparison.OrdinalIgnoreCase)) continue;
                            hasAny = true;
                            if (_excluded.Contains(sh)) { allChecked = false; break; }
                        }

                        // Toggle: nếu đang allChecked => bỏ chọn hết; ngược lại => chọn hết
                        bool targetChecked = !(hasAny && allChecked);

                        foreach (var sh in _sheets)
                        {
                            if (sh == null) continue;
                            string sp = (sh.SubsetPath ?? "").Trim();
                            if (!string.Equals(sp, subset, StringComparison.OrdinalIgnoreCase)) continue;

                            if (targetChecked) _excluded.Remove(sh);
                            else _excluded.Add(sh);
                        }

                        SyncChecks();
                        UpdateAllPreviews();
                        UpdateSelectionInfo();
                        dgv.Invalidate();
                        return;
                    }
                }

                // Click vào ô STT của header row để thu gọn/bung subset
                if (dgv.Columns[e.ColumnIndex].Name != "STT") return;

                var r = dgv.Rows[e.RowIndex];
                if (r != null && r.Tag is string && ((string)r.Tag).StartsWith("__SUBSET__", StringComparison.Ordinal))
                {
                    string sk = "";
                    try { sk = ((string)r.Tag).Substring("__SUBSET__".Length); } catch { sk = ""; }
                    bool cur = false;
                    try { cur = _subsetCollapsed.ContainsKey(sk) && _subsetCollapsed[sk]; } catch { cur = false; }
                    _subsetCollapsed[sk] = !cur;
                    BuildRows();
                    UpdateAllPreviews();
                    UpdateSelectionInfo();
                }
            };

            // Nút "..." để duyệt lại DWG cho từng sheet
            dgv.CellContentClick += (s, e) =>
            {
                if (e.RowIndex < 0) return;
                if (e.ColumnIndex < 0) return;

                if (dgv.Columns[e.ColumnIndex].Name != "DwgBrowse") return;

                var row = dgv.Rows[e.RowIndex];
                var sheet = row.Tag as SheetInfo;
                if (sheet == null) return;

                using (var dlg = new OpenFileDialog())
                {
                    dlg.Filter = "DWG (*.dwg)|*.dwg";
                    dlg.Title = "Chọn file DWG";
                    dlg.Multiselect = false;

                    try
                    {
                        string current = sheet.DwgPath ?? "";
                        if (!string.IsNullOrWhiteSpace(current))
                        {
                            dlg.InitialDirectory = Path.GetDirectoryName(current);
                            dlg.FileName = Path.GetFileName(current);
                        }
                    }
                    catch { }

                    if (dlg.ShowDialog(this) != DialogResult.OK) return;

                    // Set cell -> sẽ kích hoạt CellValueChanged + propagate DWG path theo rule hiện tại
                    row.Cells["DwgPath"].Value = dlg.FileName;
                    dgv.EndEdit();
                }
            };
            dgv.CellValueChanged += (s, e) =>
            {
                if (_bulk || e.RowIndex < 0) return;
                var row = dgv.Rows[e.RowIndex];
                var sheet = row.Tag as SheetInfo;
                if (sheet == null) return;
                string col = dgv.Columns[e.ColumnIndex].Name;

                if (col == "Sel")
                {
                    bool isChecked = Convert.ToBoolean(row.Cells[0].Value ?? false);
                    ApplyCheck(sheet, isChecked);
                    if (_shiftDown && _lastCheckRow >= 0 && _lastCheckRow != e.RowIndex)
                    {
                        int a = Math.Min(_lastCheckRow, e.RowIndex);
                        int b = Math.Max(_lastCheckRow, e.RowIndex);
                        _bulk = true;
                        for (int i = a; i <= b; i++)
                        {
                            dgv.Rows[i].Cells[0].Value = isChecked;
                            var sh = dgv.Rows[i].Tag as SheetInfo;
                            if (sh != null) ApplyCheck(sh, isChecked);
                        }
                        _bulk = false;
                    }
                    _lastCheckRow = e.RowIndex;
                    _shiftDown = false;
                    return;
                }

                if (col == "DwgPath")
                {
                    // Nếu sửa DWG path ở 1 sheet thì tất cả sheet dùng cùng DWG cũ cũng phải đổi theo
                    string oldPath = sheet.DwgPath ?? "";
                    string newPath = Str(row, "DwgPath");
                    if (!string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase))
                    {
                        _dwgExistsCache.Remove(oldPath);
                        _dwgExistsCache.Remove(newPath);
                        foreach (var sh in _sheets)
                        {
                            if (string.Equals((sh.DwgPath ?? ""), oldPath, StringComparison.OrdinalIgnoreCase))
                                sh.DwgPath = newPath;
                        }

                        // cập nhật UI (các row đang hiển thị)
                        _bulk = true;
                        foreach (DataGridViewRow r in dgv.Rows)
                        {
                            var sh2 = r.Tag as SheetInfo;
                            if (sh2 != null && string.Equals((sh2.DwgPath ?? ""), newPath, StringComparison.OrdinalIgnoreCase))
                                r.Cells["DwgPath"].Value = newPath;
                        }
                        _bulk = false;
                    }
                }

                CommitRow(row, sheet);
                UpdateAllPreviews();
                UpdateSelectionInfo();
            };
            card3.Controls.Add(dgv);

            BuildRows();

            const int btnTop = 754;
            // Info: đã chọn bao nhiêu sheet / tổng
            lblSelInfo = new Label
            {
                Text = "",
                Left = 16,
                Top = btnTop + 5,
                Width = 205,
                Height = 22,
                Anchor = AnchorStyles.Bottom | AnchorStyles.Left,
                ForeColor = Color.FromArgb(80, 80, 80)
            };
            Controls.Add(lblSelInfo);

            btnAll = new RoundedButton { Text = "Chọn tất cả", Left = 230, Top = btnTop, Width = 120, Height = 32, Anchor = AnchorStyles.Bottom | AnchorStyles.Left };
            StyleSecondary(btnAll);
            btnAll.Click += (s, e) => { _excluded.Clear(); SyncChecks(); UpdateAllPreviews(); };
            Controls.Add(btnAll);

            btnNone = new RoundedButton { Text = "Bỏ chọn tất cả", Left = 358, Top = btnTop, Width = 130, Height = 32, Anchor = AnchorStyles.Bottom | AnchorStyles.Left };
            StyleSecondary(btnNone);
            btnNone.Click += (s, e) => { _excluded.Clear(); foreach (var sh in _sheets) _excluded.Add(sh); SyncChecks(); UpdateAllPreviews(); };
            Controls.Add(btnNone);

            btnExport = new RoundedButton { Text = "Xuất Excel", Left = 1058, Top = btnTop, Width = 120, Height = 32, Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
            StyleSecondary(btnExport);
            btnExport.Click += (s, e) => ExportToExcel();
            Controls.Add(btnExport);

            btnSave = new RoundedButton { Text = "Lưu Sheet Set", Left = 1186, Top = btnTop, Width = 150, Height = 32, Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
            StylePrimary(btnSave);
            btnSave.Click += (s, e) =>
            {
                try
                {
                    CommitAll();

                    // Lưu ngay và GIỮ form đang mở (không đóng form)
                    var doc = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument;
                    var ed = doc == null ? null : doc.Editor;

                    SaveResult sr = SheetSetWriter.Save(_sheets, DeletedSheets, ed);

                    if (ed != null)
                    {
                        ed.WriteMessage("\nĐã lưu {0} sheet. Revision ghi được: {1}, không ghi được: {2}.",
                        sr.SheetsSaved, sr.RevisionOk, sr.RevisionFail);
                        foreach (var w in sr.Warnings) ed.WriteMessage("\n- " + w);
                    }

                    string saveTitle = sr.CommitSucceeded ? "Đã lưu Sheet Set." : "Không thể commit Sheet Set.";
                    MessageBox.Show(
                    this,
                    saveTitle + "\nSheets processed: " + sr.SheetsSaved
                    + "\nRevision OK: " + sr.RevisionOk
                    + "\nRevision Fail: " + sr.RevisionFail
                    + (sr.Warnings.Count > 0 ? ("\n\nWarnings:\n- " + string.Join("\n- ", sr.Warnings.ToArray())) : ""),
                    "Lưu Sheet Set",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, "Lỗi lưu Sheet Set: " + ex.Message, "Lỗi", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };

            btnCancel = new RoundedButton { Text = "Đóng", Left = 1344, Top = btnTop, Width = 96, Height = 32, Anchor = AnchorStyles.Bottom | AnchorStyles.Right, DialogResult = DialogResult.Cancel };
            StyleSecondary(btnCancel);

            Controls.Add(btnSave); Controls.Add(btnCancel);
            FitButton(btnAll); FitButton(btnNone); FitButton(btnExport); FitButton(btnSave); FitButton(btnCancel);
            btnNone.Left = btnAll.Left + btnAll.Width + 8;
            btnCancel.Left = 1440 - btnCancel.Width;
            btnSave.Left = btnCancel.Left - 8 - btnSave.Width;
            btnExport.Left = btnSave.Left - 8 - btnExport.Width;
            btnCancel.Click += (s, e) => { try { Close(); } catch { } }; // MODELESS: DialogResult=Cancel khong tu dong dong form

            ApplyColumnVisibility();

            AcceptButton = btnPrint; CancelButton = btnCancel;

            UpdateAllPreviews();
            UpdateSelectionInfo();

            Resize += (s, e) => LayoutTopCards();
            Load += (s, e) => RestoreWindowBounds();
            Shown += (s, e) =>
            {
                RestoreWindowBounds();
                var t = new System.Windows.Forms.Timer { Interval = 200 };
                t.Tick += (s2, e2) => { t.Stop(); t.Dispose(); RestoreWindowBounds(); };
                t.Start();
            };
            FormClosed += (s, e) => SaveWindowBounds();
            LayoutTopCards();
        }

        // Nho vi tri + kich thuoc cua so SSP qua cac lan chay (%AppData%\CADtools\SSP_Window.txt)
        // — thay cho viec AutoCAD tu nho khi dung ShowModalDialog (nay da chuyen sang ShowDialog .NET).
        private static string WindowBoundsFile()
        {
            try { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CADtools", "SSP_Window.txt"); }
            catch { return null; }
        }

        private void RestoreWindowBounds()
        {
            try
            {
                string f = WindowBoundsFile();
                if (f != null && File.Exists(f))
                {
                    string[] parts = File.ReadAllText(f).Trim().Split(',');
                    bool max = parts.Length == 5 && parts[0] == "MAX";
                    int i = max ? 1 : 0;
                    int x, y, w, h;
                    if (parts.Length >= i + 4
                        && int.TryParse(parts[i], out x) && int.TryParse(parts[i + 1], out y)
                        && int.TryParse(parts[i + 2], out w) && int.TryParse(parts[i + 3], out h)
                        && w >= MinimumSize.Width && h >= MinimumSize.Height)
                    {
                        StartPosition = FormStartPosition.Manual;
                        Bounds = new Rectangle(x, y, w, h);
                        // Khong khoi phuc Maximized: mo cua so thuong + kep vao vung lam viec de hang nut footer luon hien
                    }
                }
                // Kep cua so trong vung lam viec cua man hinh: tranh hang nut footer lot xuong duoi taskbar
                var wa = Screen.FromControl(this).WorkingArea;
                if (WindowState == FormWindowState.Normal)
                {
                    if (Width > wa.Width) Width = wa.Width;
                    if (Height > wa.Height) Height = wa.Height;
                    if (Left < wa.Left) Left = wa.Left;
                    if (Top < wa.Top) Top = wa.Top;
                    if (Right > wa.Right) Left = wa.Right - Width;
                    if (Bottom > wa.Bottom) Top = wa.Bottom - Height;
                }
            }
            catch { }
        }

        private void SaveWindowBounds()
        {
            try
            {
                string f = WindowBoundsFile();
                if (f == null) return;
                Directory.CreateDirectory(Path.GetDirectoryName(f));
                Rectangle b = WindowState == FormWindowState.Maximized ? RestoreBounds : Bounds;
                string s = (WindowState == FormWindowState.Maximized ? "MAX," : "")
                    + b.X + "," + b.Y + "," + b.Width + "," + b.Height;
                File.WriteAllText(f, s);
            }
            catch { }
        }

        // Chia lai chieu rong 2 card tren khi form resize/maximize (giu ti le 712/708, khe 8px)
        private void LayoutTopCards()
        {
            try
            {
                if (card1 == null || card2 == null) return;
                int extra = ClientSize.Width - 32 - 1428;
                if (extra < 0) extra = 0;
                int w1 = 712 + extra / 2;
                card1.Width = w1;
                card2.Left = 16 + w1 + 8;
                card2.Width = 708 + (extra - extra / 2);
                if (chkFullColumns != null && chkCollapseSubsets != null)
                    chkCollapseSubsets.Left = chkFullColumns.Right + 8;
            }
            catch { }
        }

        // Sao chep Page Setup tu sheet mau (dong dang highlight) sang cac sheet da tick.
        // DWG dong: ghi thang vao file. DWG dang mo: ap dung trong bo nho (user tu luu file sau).
        private void CopyPageSetupFromCurrentRow()
        {
            try
            {
                CommitAll();

                var sample = dgv.CurrentRow == null ? null : dgv.CurrentRow.Tag as SheetInfo;
                if (sample == null)
                {
                    MessageBox.Show(this, "Hãy bấm chọn (highlight) một dòng sheet để làm sheet mẫu trước.", "Sao chép Page Setup", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                if (string.IsNullOrWhiteSpace(sample.DwgPath) || !File.Exists(sample.DwgPath) || string.IsNullOrWhiteSpace(sample.LayoutName))
                {
                    MessageBox.Show(this, "Sheet mẫu chưa có DWG/Layout hợp lệ.", "Sao chép Page Setup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                var targets = SelectedSheets.Where(s => !ReferenceEquals(s, sample)).ToList();
                if (targets.Count == 0)
                {
                    MessageBox.Show(this, "Chưa tick sheet đích nào (ngoài sheet mẫu).", "Sao chép Page Setup", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                string sampleLabel = SampleLabel(sample);
                string confirmText =
                    "Sheet mẫu: " + sampleLabel + "\n"
                    + "Layout: " + sample.LayoutName + "\n"
                    + "DWG: " + Path.GetFileName(sample.DwgPath) + "\n\n"
                    + "Sao chép Page Setup (máy in, khổ giấy, vùng in, tỉ lệ, nét in, hướng giấy...) sang " + targets.Count + " sheet đã tick?\n\n"
                    + "- DWG đang đóng: ghi thẳng vào file.\n"
                    + "- DWG đang mở: áp dụng trong bộ nhớ, cần lưu file sau.";
                if (MessageBox.Show(this, confirmText, "Sao chép Page Setup", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                    return;

                Form progressForm = null;
                Label progressLabel = null;
                ProgressBar progressBar = null;
                try
                {
                    progressForm = new Form
                    {
                        Text = "SSP - Sao chép Page Setup",
                        Width = 520,
                        Height = 135,
                        FormBorderStyle = FormBorderStyle.FixedDialog,
                        StartPosition = FormStartPosition.CenterScreen,
                        MaximizeBox = false,
                        MinimizeBox = false,
                        ShowInTaskbar = false
                    };
                    progressLabel = new Label { Left = 16, Top = 14, Width = 480, Height = 24, AutoEllipsis = true, Text = "Đang chuẩn bị..." };
                    progressBar = new ProgressBar { Left = 16, Top = 48, Width = 480, Height = 22, Minimum = 0, Maximum = 100 };
                    progressForm.Controls.Add(progressLabel);
                    progressForm.Controls.Add(progressBar);
                    Autodesk.AutoCAD.ApplicationServices.Application.ShowModelessDialog(progressForm);

                    var result = PageSetupCopier.Copy(sample, targets, (done, total, label) =>
                    {
                        try
                        {
                            if (progressBar == null || progressBar.IsDisposed) return;
                            progressBar.Value = total > 0 ? Math.Max(0, Math.Min(100, done * 100 / total)) : 100;
                            progressLabel.Text = "Đang sao chép " + done + "/" + total + ": " + label;
                            progressLabel.Refresh();
                            progressBar.Refresh();
                            System.Windows.Forms.Application.DoEvents();
                        }
                        catch { }
                    });

                    var doc = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument;
                    var ed = doc == null ? null : doc.Editor;
                    if (ed != null)
                    {
                        ed.WriteMessage("\n[SSP] Sao chép Page Setup từ '" + sampleLabel + "': " + result.Ok + " thành công, " + result.Skipped + " bỏ qua, " + result.Failed + " lỗi.");
                        foreach (var m in result.Messages) ed.WriteMessage("\n- " + m);
                    }

                    string summary = "Hoàn tất: " + result.Ok + " sheet đã sao chép, " + result.Skipped + " bỏ qua, " + result.Failed + " lỗi.";
                    if (result.Messages.Count > 0)
                    {
                        var shown = result.Messages.Take(10).ToList();
                        summary += "\n\n- " + string.Join("\n- ", shown.ToArray());
                        if (result.Messages.Count > shown.Count) summary += "\n... (chi tiết đầy đủ ở dòng lệnh AutoCAD)";
                    }
                    MessageBox.Show(this, summary, "Sao chép Page Setup", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                finally
                {
                    try { if (progressForm != null && !progressForm.IsDisposed) progressForm.Close(); } catch { }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Lỗi sao chép Page Setup: " + ex.Message, "Lỗi", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private static string SampleLabel(SheetInfo sheet)
        {
            string n = (sheet == null || sheet.Number == null) ? "" : sheet.Number.Trim();
            string t = (sheet == null || sheet.Title == null) ? "" : sheet.Title.Trim();
            if (n.Length > 0 && t.Length > 0) return n + " - " + t;
            if (t.Length > 0) return t;
            if (n.Length > 0) return n;
            return "(không tên)";
        }

        // Ban rut gon: an cac cot Rev, Rev Date, Issue Purpose, SHT, CONT de nhuong cho cho Sheet Title/Layout.
        // Cot an van giu gia tri (CommitAll/Luu Sheet Set khong doi), chi khong hien thi.
        private void ApplyColumnVisibility()
        {
            try
            {
                bool full = chkFullColumns == null || chkFullColumns.Checked;
                string[] compactCols = { "Rev", "RevDate", "Purpose", "cust::SHT", "cust::CONT" };
                foreach (string name in compactCols)
                {
                    if (dgv.Columns.Contains(name)) dgv.Columns[name].Visible = full;
                }
            }
            catch { }
        }

        private static string FullColumnsPrefPath()
        {
            try { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CADtools", "SSP_FullColumns.txt"); }
            catch { return null; }
        }

        private static bool LoadFullColumnsPref()
        {
            try
            {
                string p = FullColumnsPrefPath();
                if (string.IsNullOrWhiteSpace(p) || !File.Exists(p)) return true;
                return File.ReadAllText(p).Trim() != "0";
            }
            catch { return true; }
        }

        private static void SaveFullColumnsPref(bool full)
        {
            try
            {
                string p = FullColumnsPrefPath();
                if (string.IsNullOrWhiteSpace(p)) return;
                Directory.CreateDirectory(Path.GetDirectoryName(p));
                File.WriteAllText(p, full ? "1" : "0");
            }
            catch { }
        }

        // Thu gon/bung TAT CA subset theo tick: tick = thu gon het, bo tick = bung het.
        // (Bam +/- o cot STT van thu gon tung subset nhu cu; tick tu dong bo theo trang thai thuc.)
        private void ToggleAllSubsets(bool collapse)
        {
            try
            {
                foreach (var s in _sheets)
                {
                    string subset = (s.SubsetPath ?? "").Trim();
                    _subsetCollapsed[subset] = collapse;
                }
                BuildRows();
                UpdateAllPreviews();
                UpdateSelectionInfo();
            }
            catch { }
        }

        private void SyncSubsetToggle()
        {
            try
            {
                if (chkCollapseSubsets == null) return;
                bool allCollapsed = _sheets.Count > 0;
                foreach (var s in _sheets)
                {
                    string subset = (s.SubsetPath ?? "").Trim();
                    bool collapsed = _subsetCollapsed.ContainsKey(subset) && _subsetCollapsed[subset];
                    if (!collapsed) { allCollapsed = false; break; }
                }
                _syncingSubsetToggle = true;
                chkCollapseSubsets.Checked = allCollapsed;
                _syncingSubsetToggle = false;
            }
            catch { _syncingSubsetToggle = false; }
        }

        private void LoadPlotStyles()
        {
            try
            {
                var doc = Autodesk.AutoCAD.ApplicationServices.Application.DocumentManager.MdiActiveDocument;
                if (doc == null) return;

                using (doc.LockDocument())
                using (var settings = new PlotSettings(false))
                {
                    var validator = PlotSettingsValidator.Current;
                    try { validator.SetPlotConfigurationName(settings, "DWG To PDF.pc3", null); } catch { }
                    try { validator.RefreshLists(settings); } catch { }

                    cbStyle.Items.Add("None");
                    var styles = validator.GetPlotStyleSheetList();
                    if (styles != null)
                    {
                        foreach (string style in styles)
                            if (!string.IsNullOrWhiteSpace(style)) cbStyle.Items.Add(style);
                    }

                    int monochromeIndex = -1;
                    for (int i = 0; i < cbStyle.Items.Count; i++)
                    {
                        string style = Convert.ToString(cbStyle.Items[i]);
                        if (!string.IsNullOrWhiteSpace(style) && style.IndexOf("monochrome.ctb", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            monochromeIndex = i;
                            break;
                        }
                    }
                    cbStyle.SelectedIndex = monochromeIndex >= 0 ? monochromeIndex : 0;
                }
            }
            catch
            {
                if (cbStyle.Items.Count == 0) cbStyle.Items.Add("None");
                if (cbStyle.SelectedIndex < 0 && cbStyle.Items.Count > 0) cbStyle.SelectedIndex = 0;
            }
        }

        private void ApplyCheck(SheetInfo sheet, bool isChecked)
        {
            if (isChecked) _excluded.Remove(sheet); else _excluded.Add(sheet);
            UpdateSelectionInfo();
        }

        private void DeleteCheckedSheets()
        {
            var toDelete = _sheets.Where(s => s != null && !_excluded.Contains(s)).ToList();
            if (toDelete.Count == 0)
            {
                MessageBox.Show(this, "Chưa chọn sheet để xóa.", "Xóa sheet", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (MessageBox.Show(this,
                "Xóa " + toDelete.Count + " sheet khỏi Sheet Set? Thao tác sẽ ghi vào .dst khi lưu.",
                "Xóa sheet", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
                return;

            foreach (var sheet in toDelete)
            {
                if (!DeletedSheets.Contains(sheet)) DeletedSheets.Add(sheet);
                _sheets.Remove(sheet);
            }

            _excluded.Clear();
            BuildRows();
            UpdateAllPreviews();
            UpdateSelectionInfo();
        }

        private void AddCol(string name, string header, int width, bool readOnly)
        {
            dgv.Columns.Add(new DataGridViewTextBoxColumn { Name = name, HeaderText = header, Width = width, FillWeight = width, ReadOnly = readOnly, SortMode = DataGridViewColumnSortMode.NotSortable });
        }

        private void BuildFieldList()
        {
            var tokens = new System.Collections.Generic.List<string> { "SheetNumber", "SheetTitle", "SheetDesc", "SheetSetName", "LayoutName", "DwgName", "Revision", "RevisionDate", "IssuePurpose" };
            var customShow = new[] { "SHT", "CONT" };
            var customKeys = _sheets.SelectMany(s => s.Custom.Keys)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(k => customShow.Any(w => string.Equals(w, k, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(k => Array.FindIndex(customShow, w => string.Equals(w, k, StringComparison.OrdinalIgnoreCase)));
            foreach (var k in customKeys) tokens.Add(k);
            foreach (var tok in tokens) cbField.Items.Add(tok);
            if (cbField.Items.Count > 0) cbField.SelectedIndex = 0;
        }

        // Chen $(Field) dang chon trong dropdown vao o Ten file PDF tai vi tri con tro
        private void InsertFieldToken()
        {
            string field = Convert.ToString(cbField == null ? null : cbField.SelectedItem);
            if (string.IsNullOrWhiteSpace(field)) return;
            string token = "$(" + field + ")";
            int i = txtTemplate.SelectionStart;
            txtTemplate.Text = txtTemplate.Text.Insert(i, token);
            txtTemplate.SelectionStart = i + token.Length;
            txtTemplate.Focus();
        }

        private void BuildRows()
        {
            _bulk = true;
            // Treo layout khi dung lai toan bo dong (sheet set hang tram sheet):
            // tranh DataGridView tinh lai layout sau tung dong duoc them.
            try { dgv.SuspendLayout(); } catch { }
            try
            {
                dgv.Rows.Clear();

                string lastSubset = null;

                for (int idx = 0; idx < _sheets.Count; idx++)
                {
                    var s = _sheets[idx];
                    string subset = (s == null ? "" : (s.SubsetPath ?? "")).Trim();

                    // Khi chuyển subset, chèn 1 dòng tiêu đề (group header) trước sheet đầu tiên của subset
                    if (!string.Equals(lastSubset, subset, StringComparison.OrdinalIgnoreCase))
                    {
                        int hi = dgv.Rows.Add();
                        var hr = dgv.Rows[hi];
                        hr.Tag = "__SUBSET__" + (subset ?? ""); // header row
                        hr.ReadOnly = true;

                        // Style header row
                        hr.DefaultCellStyle.BackColor = Color.FromArgb(234, 244, 238);
                        hr.DefaultCellStyle.ForeColor = Color.FromArgb(20, 83, 45);
                        hr.DefaultCellStyle.Font = new Font(Font, FontStyle.Bold);

                        // Header: ghi tên subset vào cột "Sheet Number" (đỡ phải gộp cột)
                        hr.Cells["Sel"].Value = false;
                        hr.Cells["STT"].Value = "";
                        hr.Cells["Number"].Value = string.IsNullOrWhiteSpace(subset) ? "[ROOT]" : subset;
                        hr.Cells["Title"].Value = "";

                        lastSubset = subset;
                    }

                    // Nếu subset đang collapsed thì bỏ qua không add sheet rows
                    bool collapsed = false;
                    try { collapsed = _subsetCollapsed.ContainsKey(subset) && _subsetCollapsed[subset]; } catch { collapsed = false; }
                    if (collapsed) continue;

                    int i = dgv.Rows.Add();
                    var row = dgv.Rows[i];
                    row.Tag = s;
                    row.Cells["Sel"].Value = !_excluded.Contains(s);
                    // STT cố định theo thứ tự gốc của danh sách sheet (idx + 1), không đổi khi collapse
                    row.Cells["STT"].Value = (idx + 1).ToString();
                    row.Cells["Number"].Value = s.Number;
                    row.Cells["Title"].Value = s.Title;
                    row.Cells["Rev"].Value = s.Revision;
                    row.Cells["RevDate"].Value = s.RevisionDate;
                    row.Cells["Purpose"].Value = s.IssuePurpose;
                    row.Cells["LayoutName"].Value = s.LayoutName;
                    row.Cells["DwgPath"].Value = s.DwgPath;
                    foreach (var k in _customKeys)
                    {
                        string v; s.Custom.TryGetValue(k, out v);
                        row.Cells["cust::" + k].Value = v ?? "";
                    }
                }
            }
            finally { _bulk = false; try { dgv.ResumeLayout(); } catch { } }
            SyncSubsetToggle();
        }

        private void SyncChecks()
        {
            _bulk = true;
            foreach (DataGridViewRow row in dgv.Rows)
            {
                var s = row.Tag as SheetInfo;
                if (s != null) row.Cells["Sel"].Value = !_excluded.Contains(s);
            }
            _bulk = false;
            UpdateSelectionInfo();
        }

        private SheetInfo FirstSelected()
        {
            foreach (var s in _sheets) if (!_excluded.Contains(s)) return s;
            return _sheets.Count > 0 ? _sheets[0] : null;
        }

        private void UpdateAllPreviews()
        {
            if (dgv == null) return;
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string mergedName = null;
            if (chkMerged.Checked)
            {
                mergedName = SsmNaming.EnsurePdf(SsmNaming.SanitizeFile(SsmNaming.Resolve(Template, FirstSelected(), true)));
                if (string.IsNullOrWhiteSpace(mergedName)) mergedName = "MergedSheets.pdf";
            }
            foreach (DataGridViewRow row in dgv.Rows)
            {
                var s = row.Tag as SheetInfo;
                if (s == null) continue;
                string fileName;
                if (chkMerged.Checked) fileName = mergedName;
                else
                {
                    string name = SsmNaming.SanitizeFile(SsmNaming.Resolve(Template, s, false));
                    if (string.IsNullOrWhiteSpace(name)) name = s.LayoutName;
                    string baseName = name; int n = 2;
                    while (!used.Add(name)) name = baseName + " (" + (n++) + ")";
                    fileName = SsmNaming.EnsurePdf(name);
                }
                row.Cells["File"].Value = fileName;
            }
        }

        private void CommitRow(DataGridViewRow row, SheetInfo s)
        {
            s.Number = Str(row, "Number");
            s.Title = Str(row, "Title");
            s.Revision = Str(row, "Rev");
            s.RevisionDate = Str(row, "RevDate");
            s.IssuePurpose = Str(row, "Purpose");
            s.LayoutName = Str(row, "LayoutName");
            s.DwgPath = Str(row, "DwgPath");
            s.EditableCustomKeys = _customKeys;
            foreach (var k in _customKeys) s.Custom[k] = Str(row, "cust::" + k);
        }

        private void CommitAll()
        {
            dgv.EndEdit();
            foreach (DataGridViewRow row in dgv.Rows)
            {
                var s = row.Tag as SheetInfo;
                if (s != null) CommitRow(row, s);
            }
        }

        private void UpdateSelectionInfo()
        {
            try
            {
                if (lblSelInfo == null) return;
                int total = _sheets == null ? 0 : _sheets.Count;
                int selected = total - (_excluded == null ? 0 : _excluded.Count);
                if (selected < 0) selected = 0;
                lblSelInfo.Text = "Đã chọn " + selected + "/" + total + " sheet.";
            }
            catch { }
        }

        private void ExportToExcel()
        {
            try
            {
                dgv.EndEdit();
                using (var dlg = new SaveFileDialog { Title = "Xuất bảng Sheet Set ra Excel", Filter = "CSV (mở bằng Excel)|*.csv", FileName = "SheetSet_" + DateTime.Now.ToString("yyyyMMdd_HHmm") + ".csv" })
                {
                    if (dlg.ShowDialog(this) != DialogResult.OK) return;

                    string sep = CultureInfo.CurrentCulture.TextInfo.ListSeparator;
                    if (string.IsNullOrEmpty(sep)) sep = ",";

                    var sb = new StringBuilder();
                    var headers = new System.Collections.Generic.List<string>();
                    foreach (DataGridViewColumn c in dgv.Columns)
                        if (c.Visible && c.Name != "Sel") headers.Add(Csv(c.HeaderText, sep));
                    sb.AppendLine(string.Join(sep, headers.ToArray()));

                    foreach (DataGridViewRow row in dgv.Rows)
                    {
                        if (row.IsNewRow) continue;
                        if (row.Tag is string && ((string)row.Tag).StartsWith("__SUBSET__", StringComparison.Ordinal)) continue;
                        var cells = new System.Collections.Generic.List<string>();
                        foreach (DataGridViewColumn c in dgv.Columns)
                        {
                            if (!c.Visible || c.Name == "Sel") continue;
                            var v = row.Cells[c.Index].Value;
                            cells.Add(Csv(v == null ? "" : v.ToString(), sep));
                        }
                        sb.AppendLine(string.Join(sep, cells.ToArray()));
                    }

                    File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));

                    if (MessageBox.Show("Đã xuất: " + dlg.FileName + Environment.NewLine + "Mở file ngay?", "Xuất Excel", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                        Process.Start(new ProcessStartInfo(dlg.FileName) { UseShellExecute = true });
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("Không xuất được: " + ex.Message, "Lỗi", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private static string Csv(string s, string sep)
        {
            return SheetBlockPlotLogic.Csv(s, sep, false);
        }

        private static string Str(DataGridViewRow row, string col)
        {
            var v = row.Cells[col].Value;
            return v == null ? "" : v.ToString();
        }

        // ---- Phong cach VietconSoft (VC1): card trang tren nen #FAFAFA, primary xanh la #217346 ----
        private static readonly Color VcPrimary = Color.FromArgb(33, 115, 70);
        private static readonly Color VcBorder = Color.FromArgb(229, 231, 235);
        private static readonly Color VcText = Color.FromArgb(17, 24, 39);
        private static readonly Color VcLabel = Color.FromArgb(31, 41, 55);
        private static readonly Color VcMuted = Color.FromArgb(107, 114, 128);

        private CardPanel MakeCard(int left, int top, int width, int height, string caption, AnchorStyles anchor, bool divider)
        {
            var card = new CardPanel { Left = left, Top = top, Width = width, Height = height, Anchor = anchor };
            var cap = new Label { Text = caption, Left = 14, Top = 6, AutoSize = true, UseMnemonic = false, Font = new Font("Segoe UI", 11f, FontStyle.Bold), ForeColor = VcText };
            card.Controls.Add(cap);
            if (divider)
            {
                var div = new Panel { Left = 14, Top = 27, Width = width - 28, Height = 1, BackColor = VcBorder, Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
                card.Controls.Add(div);
            }
            Controls.Add(card);
            return card;
        }

        private static Label FieldLabel(string text, int left, int top, int width)
        {
            return new Label { Text = text, Left = left, Top = top, AutoSize = true, Font = new Font("Segoe UI", 9f, FontStyle.Bold), ForeColor = VcLabel };
        }

        // Thu gon chieu rong nut vua text (do bang TextRenderer + dem 28px)
        private static void FitButton(Button b)
        {
            b.Width = TextRenderer.MeasureText(b.Text, b.Font).Width + 28;
        }

        private static void StylePrimary(Button b)
        {
            b.BackColor = VcPrimary;
            b.ForeColor = Color.White;
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderSize = 0;
            b.Font = new Font("Segoe UI", 9.75f, FontStyle.Bold);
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

        // Panel card: nen trang, vien #E5E7EB, bo goc 10px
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
                    Region = new Region(path);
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
                    Region = new Region(path);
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