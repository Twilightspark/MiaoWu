using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using MiaoWu.Core.Documents;
using MiaoWu.Core.Text;

namespace MiaoWu.App.ViewModels
{
    /// <summary>
    /// Word / Excel / PowerPoint 只读预览。只展示内容，不提供编辑与保存；
    /// 解析由 Infrastructure 的 OOXML 读取器完成，失败时整页退化成提示卡。
    /// </summary>
    public sealed class OfficeDocumentViewModel : DocumentContentViewModel
    {
        private OfficeSheetViewModel _selectedSheet;

        public OfficeDocumentViewModel(OfficePreview preview)
        {
            Preview = preview ?? new OfficePreview();
            FileName = string.IsNullOrEmpty(Preview.FileName)
                ? Path.GetFileName(Preview.FilePath ?? string.Empty)
                : Preview.FileName;

            Sheets = new ObservableCollection<OfficeSheetViewModel>();
            Slides = new ObservableCollection<OfficeSlide>(Preview.Slides ?? new OfficeSlide[0]);
            Paragraphs = new ObservableCollection<OfficeParagraph>(Preview.Paragraphs ?? new OfficeParagraph[0]);

            if (Preview.Sheets != null)
            {
                foreach (OfficeSheet sheet in Preview.Sheets)
                {
                    Sheets.Add(new OfficeSheetViewModel(sheet));
                }
            }

            if (Sheets.Count > 0)
            {
                _selectedSheet = Sheets[0];
            }

            MetaText = DocumentMetaFormatter.Format(
                KindName,
                TextNewLineStyle.None,
                Preview.ByteLength,
                0);
        }

        public OfficePreview Preview { get; }

        public string FileName { get; }

        public bool IsWord
        {
            get { return Preview.Kind == OfficePreviewKind.Word; }
        }

        public bool IsExcel
        {
            get { return Preview.Kind == OfficePreviewKind.Excel; }
        }

        public bool IsPowerPoint
        {
            get { return Preview.Kind == OfficePreviewKind.PowerPoint; }
        }

        public string KindName
        {
            get
            {
                switch (Preview.Kind)
                {
                    case OfficePreviewKind.Excel:
                        return "Excel";
                    case OfficePreviewKind.PowerPoint:
                        return "PowerPoint";
                    default:
                        return "Word";
                }
            }
        }

        public string InfoText
        {
            get
            {
                string text = KindName + " · " + FileSizeFormatter.Format(Preview.ByteLength);
                if (Preview.IsTruncated)
                {
                    text += " · 内容已截断";
                }

                return text;
            }
        }

        public string WarningText
        {
            get { return Preview.Warning ?? string.Empty; }
        }

        public bool HasWarning
        {
            get { return !string.IsNullOrEmpty(WarningText); }
        }

        public bool IsEmpty
        {
            get
            {
                if (IsWord)
                {
                    return Paragraphs.Count == 0;
                }

                if (IsExcel)
                {
                    return Sheets.Count == 0;
                }

                return Slides.Count == 0;
            }
        }

        public ObservableCollection<OfficeParagraph> Paragraphs { get; }

        public ObservableCollection<OfficeSheetViewModel> Sheets { get; }

        public ObservableCollection<OfficeSlide> Slides { get; }

        public OfficeSheetViewModel SelectedSheet
        {
            get { return _selectedSheet; }
            set
            {
                if (SetProperty(ref _selectedSheet, value))
                {
                    OnPropertyChanged(nameof(SelectedSheetRows));
                    OnPropertyChanged(nameof(SelectedSheetName));
                }
            }
        }

        public ObservableCollection<ExcelRowViewModel> SelectedSheetRows
        {
            get { return _selectedSheet == null ? new ObservableCollection<ExcelRowViewModel>() : _selectedSheet.Rows; }
        }

        public string SelectedSheetName
        {
            get { return _selectedSheet == null ? string.Empty : _selectedSheet.Name; }
        }

    }

    /// <summary>Excel 的一个工作表：行 / 列已裁剪，第一行按表头处理。</summary>
    public sealed class OfficeSheetViewModel
    {
        public OfficeSheetViewModel(OfficeSheet sheet)
        {
            Name = sheet == null ? string.Empty : sheet.Name ?? string.Empty;
            Rows = new ObservableCollection<ExcelRowViewModel>();
            IReadOnlyList<IReadOnlyList<string>> rows = sheet == null ? null : sheet.Rows;
            if (rows == null)
            {
                return;
            }

            int index = 0;
            foreach (IReadOnlyList<string> row in rows)
            {
                Rows.Add(new ExcelRowViewModel(row, index == 0));
                index++;
            }
        }

        public string Name { get; }

        public ObservableCollection<ExcelRowViewModel> Rows { get; }

        public override string ToString()
        {
            return Name;
        }
    }

    /// <summary>Excel 的一行：第一行是表头，单元格按列序平铺。</summary>
    public sealed class ExcelRowViewModel
    {
        public ExcelRowViewModel(IReadOnlyList<string> cells, bool isHeader)
        {
            IsHeader = isHeader;
            var cellsList = new List<string>();
            if (cells != null)
            {
                foreach (string cell in cells)
                {
                    cellsList.Add(cell ?? string.Empty);
                }
            }

            Cells = cellsList;
        }

        public bool IsHeader { get; }

        public IReadOnlyList<string> Cells { get; }

    }
}
