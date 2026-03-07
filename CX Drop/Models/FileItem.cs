using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Windows.UI.Xaml.Media.Imaging;

namespace CX_Drop.Models
{
    public class FileItem : INotifyPropertyChanged
    {
        private bool _isSelected;
        private BitmapImage _icon;
        private bool _isPinned;
        private string _fileName;
        private long _sequence;
        private DateTimeOffset? _pinTime;

        public string FileName
        {
            get => _fileName;
            set { _fileName = value; OnPropertyChanged(); OnPropertyChanged(nameof(DisplayFileName)); }
        }
        public long FileSize { get; set; }
        public DateTimeOffset UploadTime { get; set; }
        public string FilePath { get; set; }
        public bool IsImage { get; set; }

        public BitmapImage Icon
        {
            get => _icon;
            set { _icon = value; OnPropertyChanged(); }
        }

        public bool IsSelected
        {
            get => _isSelected;
            set { _isSelected = value; OnPropertyChanged(); }
        }

        // New property to indicate if this file is pinned (should appear at top)
        public bool IsPinned
        {
            get => _isPinned;
            set { _isPinned = value; OnPropertyChanged(); OnPropertyChanged(nameof(DisplayPinText)); }
        }

        // Sequence used to preserve original insertion order
        public long Sequence
        {
            get => _sequence;
            set { _sequence = value; OnPropertyChanged(); }
        }

        // Time when the file was pinned; null when not pinned
        public DateTimeOffset? PinTime
        {
            get => _pinTime;
            set { _pinTime = value; OnPropertyChanged(); }
        }

        // Text to show at end when pinned — use Segoe MDL2 Assets glyph U+E718 (pin) to avoid emoji rendering issues
        public string DisplayPinText => IsPinned ? "\uE718" : string.Empty;

        // Display name (no prefix). Pin indicator is shown separately at the end.
        public string DisplayFileName => FileName ?? string.Empty;

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        // 新增显示元信息：大小（MB，保留两位）和上传时间
        public string DisplayMeta
        {
            get
            {
                var sizeMb = FileSize / 1024d / 1024d;
                return string.Format("{0:F2} MB    {1}", sizeMb, UploadTime.ToString("g"));
            }
        }
    }

    public class FileList : ObservableCollection<FileItem> { }
}