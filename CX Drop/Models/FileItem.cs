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

        public string FileName { get; set; }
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