using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using System;
using System.Collections.Generic;
using System.IO;
using AcadApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace CADtools
{
    // Sao chep Page Setup (PlotSettings) tu layout cua 1 sheet mau sang layout cua cac sheet dich.
    // - Sheet mau: chi DOC page setup (DWG dang mo thi doc tu document, DWG dong thi side-load read-only).
    // - Sheet dich: DWG dang mo -> ap dung trong bo nho (user tu luu file sau);
    //   DWG dong -> side-load, ap dung roi SaveAs giu nguyen version file goc.
    // Moi sheet loi rieng deu duoc ghi lai, khong lam dung cac sheet con lai.
    public static class PageSetupCopier
    {
        public sealed class CopyResult
        {
            public int Ok;
            public int Skipped;
            public int Failed;
            public readonly List<string> Messages = new List<string>();
        }

        // progress: (da xu ly, tong so sheet dich, nhan sheet hien tai) — co the null.
        public static CopyResult Copy(SheetInfo sample, List<SheetInfo> targets, Action<int, int, string> progress)
        {
            var result = new CopyResult();
            if (sample == null || targets == null || targets.Count == 0) return result;

            // 1) Doc page setup cua sheet mau, clone ra PlotSettings rieng
            //    (de van dung duoc sau khi side database cua sheet mau da dong).
            PlotSettings sampleSettings = null;
            Database sampleSideDb = null;
            Document sampleDoc = null;
            try
            {
                Database sdb = GetDatabase(sample, true, out sampleSideDb, out sampleDoc);
                if (sdb == null)
                {
                    result.Failed++;
                    result.Messages.Add("Sheet mau " + Label(sample) + ": khong mo duoc DWG '" + (sample.DwgPath ?? "") + "'.");
                    return result;
                }

                using (sampleDoc != null ? sampleDoc.LockDocument() : null)
                using (Transaction tr = sdb.TransactionManager.StartTransaction())
                {
                    Layout sampleLayout = FindLayout(tr, sdb, sample, OpenMode.ForRead);
                    if (sampleLayout == null)
                    {
                        result.Failed++;
                        result.Messages.Add("Sheet mau " + Label(sample) + ": khong tim thay layout '" + (sample.LayoutName ?? "") + "' trong DWG.");
                        return result;
                    }
                    sampleSettings = new PlotSettings(sampleLayout.ModelType);
                    sampleSettings.CopyFrom(sampleLayout);
                    tr.Commit();
                }
            }
            catch (Exception ex)
            {
                result.Failed++;
                result.Messages.Add("Sheet mau " + Label(sample) + ": " + ex.Message);
                return result;
            }
            finally
            {
                try { if (sampleSideDb != null) sampleSideDb.Dispose(); } catch { }
            }

            if (sampleSettings == null) return result;

            try
            {
                // 2) Nhom sheet dich theo DWG de moi file chi mo 1 lan.
                var byDwg = new Dictionary<string, List<SheetInfo>>(StringComparer.OrdinalIgnoreCase);
                var dwgOrder = new List<string>();
                foreach (SheetInfo t in targets)
                {
                    if (t == null) continue;
                    string key = NormalizeKey(t.DwgPath);
                    List<SheetInfo> list;
                    if (!byDwg.TryGetValue(key, out list))
                    {
                        list = new List<SheetInfo>();
                        byDwg[key] = list;
                        dwgOrder.Add(key);
                    }
                    list.Add(t);
                }

                int total = 0;
                foreach (var kv in byDwg) total += kv.Value.Count;
                int done = 0;

                foreach (string key in dwgOrder)
                {
                    List<SheetInfo> group = byDwg[key];
                    string dwgPath = group[0].DwgPath;

                    Database sideDb = null;
                    Document openDoc = null;
                    Database db = null;
                    bool dbReady = false;
                    string dbError = null;

                    try
                    {
                        db = GetDatabase(group[0], false, out sideDb, out openDoc);
                        dbReady = db != null;
                        if (!dbReady) dbError = "khong mo duoc DWG";
                    }
                    catch (Exception ex)
                    {
                        dbError = ex.Message;
                    }

                    if (!dbReady)
                    {
                        foreach (SheetInfo t in group)
                        {
                            result.Failed++;
                            result.Messages.Add(Label(t) + ": " + (dbError ?? "khong mo duoc DWG") + " ('" + (dwgPath ?? "") + "').");
                            done++;
                            Report(progress, done, total, Label(t));
                        }
                        try { if (sideDb != null) sideDb.Dispose(); } catch { }
                        continue;
                    }

                    int appliedInDwg = 0;
                    foreach (SheetInfo t in group)
                    {
                        try
                        {
                            if (string.IsNullOrWhiteSpace(t.LayoutName))
                            {
                                result.Skipped++;
                                result.Messages.Add(Label(t) + ": sheet khong co Layout.");
                            }
                            else
                            {
                                using (openDoc != null ? openDoc.LockDocument() : null)
                                using (Transaction tr = db.TransactionManager.StartTransaction())
                                {
                                    Layout layout = FindLayout(tr, db, t, OpenMode.ForWrite);
                                    if (layout == null)
                                    {
                                        result.Skipped++;
                                        result.Messages.Add(Label(t) + ": khong tim thay layout '" + t.LayoutName + "' trong DWG.");
                                    }
                                    else if (layout.ModelType != sampleSettings.ModelType)
                                    {
                                        result.Skipped++;
                                        result.Messages.Add(Label(t) + ": khac loai Model/Paper so voi sheet mau.");
                                    }
                                    else
                                    {
                                        using (var ps = new PlotSettings(layout.ModelType))
                                        {
                                            ps.CopyFrom(sampleSettings);
                                            try { PlotSettingsValidator.Current.RefreshLists(ps); } catch { }
                                            layout.CopyFrom(ps);
                                        }
                                        tr.Commit();
                                        appliedInDwg++;
                                        result.Ok++;
                                        if (openDoc != null)
                                            result.Messages.Add(Label(t) + ": da ap dung (DWG dang mo — nho luu file).");
                                    }
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            result.Failed++;
                            result.Messages.Add(Label(t) + ": " + ex.Message);
                        }
                        done++;
                        Report(progress, done, total, Label(t));
                    }

                    // DWG dong (side-load): ghi lai file, giu nguyen version goc.
                    if (sideDb != null && appliedInDwg > 0)
                    {
                        try
                        {
                            sideDb.SaveAs(dwgPath, true, sideDb.OriginalFileVersion, null);
                        }
                        catch
                        {
                            try { sideDb.SaveAs(dwgPath, true, DwgVersion.Current, null); }
                            catch (Exception ex)
                            {
                                // Da ap dung trong database nhung khong ghi duoc file -> tinh lai la loi.
                                result.Ok -= appliedInDwg;
                                result.Failed += appliedInDwg;
                                result.Messages.Add("Khong ghi duoc file '" + (dwgPath ?? "") + "': " + ex.Message);
                            }
                        }
                    }

                    try { if (sideDb != null) sideDb.Dispose(); } catch { }
                }
            }
            finally
            {
                try { sampleSettings.Dispose(); } catch { }
            }

            return result;
        }

        // Lay Database cua sheet: DWG dang mo -> database cua document (openDoc != null, sideDb == null);
        // DWG dong -> side-load (sideDb != null, nguoi goi phai Dispose).
        // readOnly = true: mo chia se de doc; false: mo khoa de ghi + SaveAs.
        private static Database GetDatabase(SheetInfo sheet, bool readOnly, out Database sideDb, out Document openDoc)
        {
            sideDb = null;
            openDoc = null;
            if (sheet == null || string.IsNullOrWhiteSpace(sheet.DwgPath) || !File.Exists(sheet.DwgPath))
                return null;

            openDoc = FindOpenDocument(sheet.DwgPath);
            if (openDoc != null) return openDoc.Database;

            var db = new Database(false, true);
            try
            {
                db.ReadDwgFile(sheet.DwgPath,
                    readOnly ? FileOpenMode.OpenForReadAndAllShare : FileOpenMode.OpenForReadAndWriteNoShare,
                    true, null);
                sideDb = db;
                return db;
            }
            catch
            {
                try { db.Dispose(); } catch { }
                throw;
            }
        }

        // Tim layout trong database: uu tien handle da luu (ca handle layout lan handle BTR),
        // sau do theo ten — cung quy uoc voi LayoutLocator.
        private static Layout FindLayout(Transaction tr, Database db, SheetInfo sheet, OpenMode mode)
        {
            var dict = tr.GetObject(db.LayoutDictionaryId, OpenMode.ForRead) as DBDictionary;
            if (dict == null) return null;

            Layout byName = null;
            string wantHandle = (sheet.LayoutHandle ?? "").Trim();
            string wantName = (sheet.LayoutName ?? "").Trim();

            foreach (DBDictionaryEntry entry in dict)
            {
                DBObject obj = tr.GetObject(entry.Value, OpenMode.ForRead);
                Layout layout = obj as Layout;
                BlockTableRecord btr = obj as BlockTableRecord;
                if (layout == null && btr != null && !btr.LayoutId.IsNull)
                    layout = tr.GetObject(btr.LayoutId, OpenMode.ForRead) as Layout;
                if (layout == null) continue;
                if (btr == null && !layout.BlockTableRecordId.IsNull)
                    btr = tr.GetObject(layout.BlockTableRecordId, OpenMode.ForRead) as BlockTableRecord;

                if (wantHandle.Length > 0)
                {
                    bool handleHit =
                        string.Equals(layout.Handle.ToString(), wantHandle, StringComparison.OrdinalIgnoreCase)
                        || (btr != null && string.Equals(btr.Handle.ToString(), wantHandle, StringComparison.OrdinalIgnoreCase));
                    if (handleHit)
                        return tr.GetObject(layout.ObjectId, mode) as Layout;
                }

                if (byName == null && wantName.Length > 0
                    && string.Equals(layout.LayoutName ?? "", wantName, StringComparison.OrdinalIgnoreCase))
                    byName = layout;
            }

            if (byName != null)
                return tr.GetObject(byName.ObjectId, mode) as Layout;
            return null;
        }

        private static Document FindOpenDocument(string dwgPath)
        {
            string fullPath;
            try { fullPath = Path.GetFullPath(dwgPath); }
            catch { fullPath = dwgPath; }

            foreach (Document document in AcadApp.DocumentManager)
            {
                try
                {
                    string openPath = document.Database.Filename;
                    if (string.IsNullOrWhiteSpace(openPath)) continue;
                    if (string.Equals(Path.GetFullPath(openPath), fullPath, StringComparison.OrdinalIgnoreCase))
                        return document;
                }
                catch { }
            }
            return null;
        }

        private static string NormalizeKey(string dwgPath)
        {
            try { return Path.GetFullPath(dwgPath ?? ""); }
            catch { return dwgPath ?? ""; }
        }

        private static string Label(SheetInfo sheet)
        {
            string n = (sheet == null || sheet.Number == null) ? "" : sheet.Number.Trim();
            string t = (sheet == null || sheet.Title == null) ? "" : sheet.Title.Trim();
            if (n.Length > 0 && t.Length > 0) return n + " - " + t;
            if (t.Length > 0) return t;
            if (n.Length > 0) return n;
            return "(khong ten)";
        }

        private static void Report(Action<int, int, string> progress, int done, int total, string label)
        {
            if (progress == null) return;
            try { progress(done, total, label); } catch { }
        }
    }
}
