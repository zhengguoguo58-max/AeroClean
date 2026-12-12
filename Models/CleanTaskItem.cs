using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace AeroClean.Models
{
    public enum TaskRunState
    {
        Idle,
        Scanning,
        Running,
        Done,
        Warning,
        Skipped,
        Error
    }

    public class CleanTaskItem : INotifyPropertyChanged
    {
        private bool _isSelected;
        private string _subtitle = string.Empty;
        private string _sizeText = "待扫描";
        private string _statusText = "就绪";
        private TaskRunState _state = TaskRunState.Idle;
        private long _scannedBytes;
        private long _attemptedBytes;
        private long _freedBytes;
        private string? _statusDetail;

        public string Id { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string IconGlyph { get; set; } = "\uE74D";
        public bool IsRecommended { get; set; } = true;
        public bool IsSlowTask { get; set; }

        public bool IsSelected
        {
            get => _isSelected;
            set { if (_isSelected != value) { _isSelected = value; OnPropertyChanged(); } }
        }

        public string Subtitle
        {
            get => _subtitle;
            set { if (_subtitle != value) { _subtitle = value; OnPropertyChanged(); } }
        }

        public string SizeText
        {
            get => _sizeText;
            set { if (_sizeText != value) { _sizeText = value; OnPropertyChanged(); } }
        }

        public string StatusText
        {
            get => _statusText;
            set { if (_statusText != value) { _statusText = value; OnPropertyChanged(); } }
        }

        public TaskRunState State
        {
            get => _state;
            set { if (_state != value) { _state = value; OnPropertyChanged(); } }
        }

        public long ScannedBytes
        {
            get => _scannedBytes;
            set { if (_scannedBytes != value) { _scannedBytes = value; OnPropertyChanged(); } }
        }

        public long AttemptedBytes
        {
            get => _attemptedBytes;
            set { if (_attemptedBytes != value) { _attemptedBytes = value; OnPropertyChanged(); } }
        }

        public long FreedBytes
        {
            get => _freedBytes;
            set { if (_freedBytes != value) { _freedBytes = value; OnPropertyChanged(); } }
        }

        public string? StatusDetail
        {
            get => _statusDetail;
            set { if (_statusDetail != value) { _statusDetail = value; OnPropertyChanged(); } }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        protected void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
