using System;
using System.Threading.Tasks;
using System.Windows.Input;
using Dfs.Client.Core;
using Dfs.Shared.Client;
using Dfs.Shared.Messages;

namespace Dfs.Client.Desktop.ViewModels;

public sealed class LoginViewModel : ViewModelBase
{
    private IDfsClient _client;
    private readonly Action<LoginResponse, string> _onLoginSuccess;
    private readonly Func<string, IDfsClient>? _resolveClientForEndpoint;

    private string? _username = "";
    private string? _password = "";
    private string _endpoint;
    private bool _isPasswordRevealed;
    private bool _isConfirmPasswordRevealed;
    private string _errorMessage = "";
    private bool _isBusy;
    private bool _isRegisterMode;
    private string _confirmPassword = "";

    public string? Username
    {
        get => _username;
        set => SetProperty(ref _username, value);
    }

    public string? Password
    {
        get => _password;
        set => SetProperty(ref _password, value);
    }

    public string Endpoint
    {
        get => _endpoint;
        set => SetProperty(ref _endpoint, value);
    }

    public bool IsPasswordRevealed
    {
        get => _isPasswordRevealed;
        set
        {
            if (SetProperty(ref _isPasswordRevealed, value))
            {
                OnPropertyChanged(nameof(PasswordChar));
                OnPropertyChanged(nameof(RevealButtonText));
            }
        }
    }

    public char PasswordChar => _isPasswordRevealed ? '\0' : '•';
    public string RevealButtonText => _isPasswordRevealed ? "Ẩn" : "Hiện";

    public bool IsConfirmPasswordRevealed
    {
        get => _isConfirmPasswordRevealed;
        set
        {
            if (SetProperty(ref _isConfirmPasswordRevealed, value))
            {
                OnPropertyChanged(nameof(ConfirmPasswordChar));
                OnPropertyChanged(nameof(ConfirmRevealButtonText));
            }
        }
    }

    public char ConfirmPasswordChar => _isConfirmPasswordRevealed ? '\0' : '•';
    public string ConfirmRevealButtonText => _isConfirmPasswordRevealed ? "Ẩn" : "Hiện";

    public string ErrorMessage
    {
        get => _errorMessage;
        set
        {
            SetProperty(ref _errorMessage, value);
            OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrEmpty(_errorMessage);

    public bool IsBusy
    {
        get => _isBusy;
        set => SetProperty(ref _isBusy, value);
    }

    public bool IsRegisterMode
    {
        get => _isRegisterMode;
        set
        {
            if (SetProperty(ref _isRegisterMode, value))
            {
                IsPasswordRevealed = false;
                IsConfirmPasswordRevealed = false;
                OnPropertyChanged(nameof(IsLoginMode));
                OnPropertyChanged(nameof(CardTitle));
                OnPropertyChanged(nameof(CardSubtitle));
                OnPropertyChanged(nameof(PrimaryActionText));
                OnPropertyChanged(nameof(LoginTabBg));
                OnPropertyChanged(nameof(LoginTabFg));
                OnPropertyChanged(nameof(RegisterTabBg));
                OnPropertyChanged(nameof(RegisterTabFg));
                ErrorMessage = "";
            }
        }
    }
    public bool IsLoginMode => !_isRegisterMode;
    public string CardTitle => _isRegisterMode ? "Tạo tài khoản mới" : "Đăng nhập hệ thống";
    public string CardSubtitle => _isRegisterMode
        ? "Đăng ký tài khoản để sở hữu không gian lưu trữ và tạo tổ chức riêng"
        : "Đăng nhập vào hệ thống lưu trữ phân tán doanh nghiệp";
    public string PrimaryActionText => _isRegisterMode ? "ĐĂNG KÝ TÀI KHOẢN" : "ĐĂNG NHẬP HỆ THỐNG";
    public string LoginTabBg => !_isRegisterMode ? "#E21E26" : "Transparent";
    public string LoginTabFg => !_isRegisterMode ? "#FFFFFF" : "#475569";
    public string RegisterTabBg => _isRegisterMode ? "#E21E26" : "Transparent";
    public string RegisterTabFg => _isRegisterMode ? "#FFFFFF" : "#475569";

    public string ConfirmPassword
    {
        get => _confirmPassword;
        set => SetProperty(ref _confirmPassword, value);
    }

    public ICommand LoginCommand { get; }
    public ICommand SubmitAuthCommand { get; }
    public ICommand SwitchToLoginModeCommand { get; }
    public ICommand SwitchToRegisterModeCommand { get; }
    public ICommand TogglePasswordRevealCommand { get; }
    public ICommand ToggleConfirmPasswordRevealCommand { get; }
    public ICommand DismissErrorCommand { get; }
    public ICommand? SwitchToEnterpriseUiCommand { get; set; }
    public ICommand? SwitchToClassicUiCommand { get; set; }

    public LoginViewModel(IDfsClient client, Action<LoginResponse> onLoginSuccess)
        : this(client, (response, _) => onLoginSuccess(response))
    {
    }

    public LoginViewModel(
        IDfsClient client,
        Action<LoginResponse, string> onLoginSuccess,
        Func<string, IDfsClient>? resolveClientForEndpoint = null)
    {
        _client = client;
        _onLoginSuccess = onLoginSuccess;
        _resolveClientForEndpoint = resolveClientForEndpoint;

        var configuredEndpoints = DfsClientOptions.FromEnvironment().MetadataEndpoints;
        _endpoint = configuredEndpoints.Count > 0
            ? string.Join(",", configuredEndpoints)
            : DfsClientOptions.DefaultEndpoint;

        if (IsDemoFakeClient(_client))
        {
            _username = "demo";
            _password = "demo";
        }

        LoginCommand = new AsyncRelayCommand(() => ExecuteLoginAsync("auto"));
        SubmitAuthCommand = new AsyncRelayCommand(async () =>
        {
            if (IsRegisterMode) await ExecuteRegisterAsync();
            else await ExecuteLoginAsync("auto");
        });
        SwitchToLoginModeCommand = new RelayCommand(() => IsRegisterMode = false);
        SwitchToRegisterModeCommand = new RelayCommand(() => IsRegisterMode = true);
        TogglePasswordRevealCommand = new RelayCommand(() => IsPasswordRevealed = !IsPasswordRevealed);
        ToggleConfirmPasswordRevealCommand = new RelayCommand(() => IsConfirmPasswordRevealed = !IsConfirmPasswordRevealed);
        DismissErrorCommand = new RelayCommand(() => ErrorMessage = "");
    }

    public void ResetForLogout()
    {
        Username = "";
        Password = "";
        ConfirmPassword = "";
        IsPasswordRevealed = false;
        IsConfirmPasswordRevealed = false;
        IsRegisterMode = false;
        ErrorMessage = "";
    }

    private async Task ExecuteLoginAsync(string targetMode)
    {
        if (IsBusy) return;

        ErrorMessage = "";

        if (string.IsNullOrWhiteSpace(Username))
        {
            ErrorMessage = "Vui lòng nhập tên đăng nhập.";
            return;
        }

        if (string.IsNullOrEmpty(Password))
        {
            ErrorMessage = "Vui lòng nhập mật khẩu.";
            return;
        }

        IsBusy = true;

        try
        {
            // Độ trễ ngắn để tester dễ quan sát Loading indicator (28-LOGIN-08)
            await Task.Delay(250);

            var targetEndpoint = Endpoint.Trim();
            _client = _resolveClientForEndpoint?.Invoke(targetEndpoint) ?? _client;
            var response = await _client.LoginAsync(Username.Trim(), Password);
            _onLoginSuccess(response, targetMode);
        }
        catch (DfsException ex)
        {
            ErrorMessage = ex.Code switch
            {
                ErrorCode.Unauthorized => "Tên đăng nhập hoặc mật khẩu không chính xác.",
                ErrorCode.Forbidden => "Tài khoản của bạn đã bị Quản trị viên vô hiệu hóa.",
                ErrorCode.VersionMismatch => "Phiên bản giao thức của ứng dụng không tương thích với máy chủ Metadata.",
                ErrorCode.Unavailable => $"Máy chủ Metadata tại {Endpoint.Trim()} hiện không khả dụng. Vui lòng kiểm tra lại dịch vụ.",
                _ => $"Lỗi xác thực: {ex.Message} ({ex.Code})"
            };
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Không thể kết nối tới máy chủ Metadata tại {Endpoint.Trim()}. Vui lòng kiểm tra lại mạng LAN hoặc tường lửa. Chi tiết: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static bool IsDemoFakeClient(IDfsClient client) =>
        client.GetType().FullName?.StartsWith("Dfs.Fakes.", StringComparison.Ordinal) == true;

    private async Task ExecuteRegisterAsync()
    {
        if (IsBusy) return;
        ErrorMessage = "";
        var user = (Username ?? "").Trim();
        if (user.Length < 3 || user.Length > 32)
        {
            ErrorMessage = "Tên đăng nhập phải dài từ 3 đến 32 ký tự.";
            return;
        }
        if (string.IsNullOrWhiteSpace(Password) || Password.Length < 6)
        {
            ErrorMessage = "Mật khẩu phải có ít nhất 6 ký tự.";
            return;
        }
        if (!string.Equals(Password, ConfirmPassword, StringComparison.Ordinal))
        {
            ErrorMessage = "Mật khẩu xác nhận không khớp.";
            return;
        }

        IsBusy = true;
        try
        {
            var endpoint = Endpoint.Trim();
            var activeClient = _resolveClientForEndpoint is not null && !string.IsNullOrWhiteSpace(endpoint)
                ? _resolveClientForEndpoint(endpoint)
                : _client;
            _client = activeClient;
            await activeClient.RegisterAsync(user, Password);
            var loginResp = await activeClient.LoginAsync(user, Password);
            IsRegisterMode = false;
            ConfirmPassword = "";
            _onLoginSuccess(loginResp, "auto");
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
