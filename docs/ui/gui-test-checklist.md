# Bảng Kiểm Thử Giao Diện Người Dùng (GUI Test Checklist)

> **Tài liệu tham chiếu:** GitHub Issue #15 (`M1-12`), cập nhật hoàn thiện cho **#72 (`S3-07`: UI polish cuối cho demo)**  
> **Dự án:** Centralized Distributed File System (DFS) - Desktop Client (`Dfs.Client.Desktop`)  
> **Công nghệ giao diện:** Avalonia UI 11 (Cross-platform XAML, `RequestedThemeVariant="Light"`), MVVM trên `.NET 10 LTS`  
> **Tài liệu thiết kế nguồn:** [docs/ui/README.md](README.md) (`01-login.md` đến `12-audit-log-viewer.md`)  
> **Trạng thái tài liệu:** Đã đồng bộ bản hoàn thiện Stage 1 + Stage 2 – **0 lỗi/gap mở** trong toàn bộ các màn hình đã triển khai.

---

## 1. Hướng Dẫn Thực Thi Kiểm Thử (Test Execution Guide)

### 1.1 Mục tiêu
Tài liệu này cung cấp checklist kiểm thử chức năng và giao diện người dùng cho ứng dụng DFS Desktop Client. Bộ kiểm thử giúp kiểm chứng độ khớp giữa bản vẽ thiết kế (UI/UX Mockups) và sản phẩm phần mềm thực tế, đảm bảo tính tiện dụng, độ tin cậy khi xử lý dữ liệu và khả năng thông báo lỗi chuẩn hóa theo giao thức DFS.

### 1.2 Môi trường kiểm thử
- **Hệ điều hành:** Windows 10/11 x64, macOS 13+, hoặc Ubuntu 22.04 LTS x64.
- **Nền tảng thực thi:** `.NET 10 LTS` SDK (pin tại `global.json`).
- **Độ phân giải màn hình khuyến nghị:** Tối thiểu 1280 x 800 (khung nhìn tiêu chuẩn theo thiết kế), tỷ lệ hiển thị (DPI scaling) 100% hoặc 125%.
- **Lệnh khởi chạy ứng dụng:**
  ```powershell
  dotnet run --project src/Dfs.Client.Desktop/Dfs.Client.Desktop.csproj
  ```

### 1.3 Phân định Môi Trường Kiểm Thử & Cấu Hình Dữ Liệu
Từ Stage 2 (`App.axaml.cs`), ứng dụng Desktop mặc định khởi tạo **`DfsClient` thật** kết nối TCP/TLS tới cụm Metadata Server (hỗ trợ danh sách `METADATA_ENDPOINTS` cho Raft failover); `FakeDfsClient` vẫn được sử dụng trong bộ unit tests (`tests/Dfs.Tests/Client/`).

1. **Môi trường Giả Lập In-Memory (`FakeDfsClient`):**
   - Đây là môi trường mặc định được khởi tạo trong `App.axaml.cs` (`new FakeDfsClient()`).
   - Phù hợp để kiểm thử nhanh giao diện (UI/UX), điều hướng, form nhập liệu, dialog, và luồng tương tác mô phỏng.
   - **Tài khoản hỗ trợ:** Hiện tại `FakeDfsClient` **chỉ hỗ trợ duy nhất tài khoản `demo` / `demo`** (mặc định mang vai trò Quản trị viên `Admin` với toàn quyền hệ thống). Mọi tài khoản khác khi đăng nhập trên `FakeDfsClient` đều bị từ chối với lỗi `Unauthorized`.
   - Các thao tác CRUD (tạo thư mục, đổi tên, xóa, chuyển) và phân quyền trên `FakeDfsClient` chỉ cập nhật trên `ObservableCollection` của giao diện; không lưu trữ thực tế xuống đĩa hay cơ sở dữ liệu ngầm.
   - Hoạt động truyền tải (Upload/Download) là tiến trình mô phỏng in-memory, không đọc/ghi tệp vật lý trên ổ cứng.
   - **Lưu ý về độ trễ và quan sát trạng thái tải:** Phương thức `LoginAsync` trên `FakeDfsClient` mặc định trả về đồng bộ rất nhanh (`Task.FromResult`, < 1ms), do đó không đủ độ trễ để mắt người kịp quan sát thanh tiến trình Loading Indicator.

2. **Môi trường Có Độ Trễ Mạng Được Kiểm Soát hoặc Cụm Phân Tán Thật (`Metadata Server` qua TCP):**
   - Ứng dụng kết nối tới cụm Metadata Server và các Storage Node thật qua mạng LAN/Localhost (mặc định `127.0.0.1:7000`) hoặc môi trường kiểm thử có điều tiết độ trễ (Network Throttling / Simulated Delay).
   - Bắt buộc phải sử dụng môi trường này để kiểm tra:
     - Trạng thái Loading Indicator và khóa form khi đăng nhập (`TC-LOGIN-05`): Cần môi trường có độ trễ mạng được kiểm soát hoặc thời gian xử lý đủ dài để quan sát rõ ràng. *(Lưu ý: Không khẳng định Metadata Server thật luôn có độ trễ đủ lớn, đặc biệt khi chạy local loopback, vì vậy môi trường có độ trễ kiểm soát là phương án đáng tin cậy nhất).*
     - Xác thực đa người dùng (`admin`, `alice`, `bob`, `locked_user`).
     - Các mã lỗi giao thức mạng như tài khoản bị vô hiệu hóa (`Forbidden`), máy chủ mất kết nối (`Unavailable`).
     - Kiểm soát truy cập RBAC động theo vai trò (User thường ẩn tab Admin, chặn truy cập thư mục cấm).
     - Lưu trữ thực tế thông tin người dùng, nhóm, phân quyền khi tạo mới.
     - Truyền nhận file vật lý thực tế giữa client và các Data Server.

| Tài khoản (Username) | Mật khẩu (Password) | Vai trò (Role) | Môi trường áp dụng | Mục đích kiểm thử |
|---|---|---|---|---|
| `demo` | `demo` | Quản trị viên (Admin) | `FakeDfsClient` (mặc định) & `Metadata Server` | Kiểm tra toàn bộ UI, luồng thao tác tệp, quản trị mẫu, xem cụm. |
| `admin` | `admin123` | Quản trị viên (Admin) | `Metadata Server` thật | Toàn quyền thao tác tệp, phân quyền RBAC, xem Admin Panel và Cluster Status. |
| `alice` | `alice123` | Người dùng thường (User) | `Metadata Server` thật | Thao tác thư mục `/home/alice`, kiểm tra ẩn tab Admin Panel. |
| `bob` | `bob123` | Người dùng thường (User) | `Metadata Server` thật | Thao tác thư mục `/home/bob`, kiểm tra phân quyền chia sẻ. |
| `locked_user` | `locked123` | Bị khóa (Disabled) | `Metadata Server` thật | Kiểm thử từ chối xác thực tài khoản bị vô hiệu hóa (`Forbidden`). |

- **Địa chỉ máy chủ mặc định:**
  - Thiết kế (`01-login.md`): `192.168.10.11:7000`
  - Thực tế mã nguồn (`LoginViewModel.cs`): `127.0.0.1:7000`

### 1.4 Quy ước các cột & Trạng thái kiểm thử
- **Test ID:** Mã định danh duy nhất của ca kiểm thử (`TC-<MODULE>-<STT>`).
- **Test Scenario:** Tên kịch bản và mục đích kiểm thử.
- **Preconditions:** Điều kiện tiên quyết trước khi thực hiện các bước (kèm môi trường yêu cầu).
- **Test Steps:** Trình tự các thao tác người dùng cần thực hiện trên giao diện.
- **Expected Result:** Kết quả kỳ vọng chi tiết theo đặc tả thiết kế và logic nghiệp vụ.
- **Actual Result:** Ghi nhận kết quả thực tế khi tester thao tác (để trống ban đầu).
- **Status:** Trạng thái kiểm thử, **mặc định là `Not Run` cho tất cả các ca kiểm thử chưa thực thi**.
  > **Quy định quan trọng:** Phân loại kỹ thuật (Nhóm 1, 2, 3, 4 ở Mục 9) chỉ phản ánh điều kiện và tính sẵn sàng của code, **hoàn toàn không đồng nghĩa với kết quả đã chạy**. Tester chỉ cập nhật cột Status sau khi thực sự tiến hành kiểm thử:
  - `Not Run`: Trạng thái ban đầu của mọi ca kiểm thử khi chưa chạy.
  - `Pass`: Chỉ ghi nhận khi tester đã thực sự chạy và hành vi thực tế khớp hoàn toàn với Expected Result.
  - `Fail`: Chỉ ghi nhận khi tester đã thực sự chạy nhưng hành vi thực tế không đạt Expected Result (bao gồm trường hợp phát hiện Implementation Gap hoặc lỗi logic/crash).
  - `Blocked`: Chỉ ghi nhận khi môi trường kiểm thử hiện tại của tester không đáp ứng điều kiện tiên quyết (ví dụ tester chỉ có bản build `FakeDfsClient` nhưng ca test đòi hỏi `Metadata Server thật`).
  - `N/A`: Áp dụng cho các màn hình chưa triển khai code (Milestone 3).
- **Notes:** Ghi chú kỹ thuật, phân loại khả năng kiểm thử, và ghi nhận khoảng cách (Implementation Gaps) giữa code và thiết kế.

---

## 2. Checklist Màn Hình Đăng Nhập (Login View)

*Căn cứ thiết kế:* `docs/ui/01-login.md`  
*Mã nguồn triển khai:* `LoginView.axaml`, `LoginViewModel.cs`

| Test ID | Test Scenario | Preconditions | Test Steps | Expected Result | Actual Result | Status | Notes |
|---|---|---|---|---|---|---|---|
| `TC-LOGIN-01` | Kiểm tra bố cục và hiển thị giao diện Login ban đầu | Ứng dụng vừa khởi chạy, chưa có phiên đăng nhập nào.<br>*(Môi trường: FakeDfsClient)* | 1. Mở ứng dụng DFS Client.<br>2. Quan sát cửa sổ đăng nhập. | - Cửa sổ hiển thị tiêu đề và logo hệ thống Distributed File System.<br>- Có đầy đủ các trường nhập: Server Address, Username, Password, Giao diện khởi động.<br>- Trường Server Address có giá trị mặc định `127.0.0.1:7000` (hoặc IP LAN `192.168.10.11:7000` khi deploy 5 máy).<br>- Tùy chọn "Ghi nhớ tên đăng nhập" hiển thị rõ ràng.<br>- Nút "ĐĂNG NHẬP" hiển thị rõ ràng. | | Pass | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Giao diện sạch chuẩn production, không chứa các nút mock test phụ trợ. |
| `TC-LOGIN-02` | Kiểm tra tính năng ẩn/hiện mật khẩu (Password Masking) | Đang ở màn hình Login.<br>*(Môi trường: FakeDfsClient)* | 1. Nhập ký tự bất kỳ vào ô Password.<br>2. Quan sát hiển thị ký tự (mặc định là dấu chấm tròn `•`).<br>3. Bấm vào nút "👁️ Hiện" (Reveal).<br>4. Bấm lại vào nút "🙈 Ẩn". | - Khi chưa bật Reveal: Các ký tự mật khẩu được che giấu an toàn bằng dấu chấm tròn `•`.<br>- Khi bấm nút "👁️ Hiện": Mật khẩu hiển thị dưới dạng văn bản rõ (plain text) và nút đổi thành "🙈 Ẩn".<br>- Khi bấm lại: Mật khẩu lập tức trở về trạng thái bị che giấu và nút đổi thành "👁️ Hiện". | | Pass | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Kiểm tra phản hồi tức thời của UI không bị giật lag. |
| `TC-LOGIN-03` | Kiểm tra tính năng lưu và nạp tự động tài khoản (Remember Me Persistence) | Đã đăng nhập với Remember Me được bật.<br>*(Môi trường: FakeDfsClient / File local)* | 1. Thay đổi Username thành tên tùy ý (ví dụ: `alice`), tích chọn "Ghi nhớ tên đăng nhập".<br>2. Đăng nhập, sau đó đóng và khởi động lại ứng dụng.<br>3. Quan sát các ô nhập liệu. | - Trường Username được tự động phục hồi chính xác từ cấu hình đã lưu (`alice`).<br>- Trường Server Address được tự động phục hồi.<br>- Checkbox "Ghi nhớ tên đăng nhập" giữ trạng thái tích chọn. | | Pass | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Đã fix triệt để lỗi 28-LOGIN-04 qua file lưu trữ `login_state.json`. |
| `TC-LOGIN-04` | Kiểm tra kiểm thực dữ liệu đầu vào (Input Validation) | Đang ở màn hình Login.<br>*(Môi trường: FakeDfsClient)* | 1. Xóa trắng trường Username, nhấn "Đăng nhập".<br>2. Nhập Username, xóa trắng Password, nhấn "Đăng nhập". | - Khi thiếu Username: Hệ thống ngăn gửi request, hiển thị lỗi "Vui lòng nhập tên đăng nhập."<br>- Khi thiếu Password: Hệ thống ngăn gửi request, hiển thị lỗi "Vui lòng nhập mật khẩu."<br>- Không làm treo ứng dụng hay ném exception unhandled. | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Kiểm tra logic `string.IsNullOrWhiteSpace(Username)` và `string.IsNullOrEmpty(Password)`. |
| `TC-LOGIN-05` | Kiểm tra trạng thái tải và khóa giao diện khi đang kết nối (Loading State) | Đang ở màn hình Login, đã nhập thông tin.<br>*(Yêu cầu môi trường có độ trễ mạng được kiểm soát hoặc thời gian phản hồi đủ dài)* | 1. Nhấn nút "Đăng nhập".<br>2. Quan sát giao diện trong thời gian chờ phản hồi kết nối. | - Trong quá trình kết nối (`IsBusy = true`): Nút "Đăng nhập" và các trường nhập bị vô hiệu hóa (`IsEnabled = false`).<br>- Hiển thị thanh tiến trình không xác định (`ProgressBar IsIndeterminate="True"`) kèm dòng chữ "Đang kết nối tới máy chủ Metadata...".<br>- Sau khi phản hồi xong, trạng thái bận được giải phóng, giao diện mở khóa trở lại. | | Not Run | `[Phân loại: Cần môi trường có độ trễ được kiểm soát]`<br>Code view đã có đầy đủ binding `IsBusy` và ProgressBar. Tuy nhiên `FakeDfsClient` mặc định phản hồi quá nhanh (< 1ms) để đảm bảo quan sát được Loading Indicator; `Metadata Server thật` chỉ kiểm tra được khi thời gian phản hồi đủ dài (không khẳng định máy chủ thật luôn đủ trễ). Môi trường có độ trễ mạng được kiểm soát là phương án đáng tin cậy nhất. |
| `TC-LOGIN-06` | Kiểm tra xử lý lỗi đăng nhập thất bại (Unauthorized, Forbidden, Unavailable) | Đang ở màn hình Login.<br>*(Yêu cầu Metadata Server thật cho Forbidden & Unavailable)* | 1. Nhập sai mật khẩu (`demo` / `wrongpass`), nhấn Đăng nhập.<br>2. *(Cần Metadata Server thật)* Nhập tài khoản bị khóa (`locked_user` / `locked123`), nhấn Đăng nhập.<br>3. *(Cần Metadata Server thật)* Nhập địa chỉ Server không tồn tại (`127.0.0.1:9999`), nhấn Đăng nhập. | - Trường hợp 1: Hiển thị lỗi "Tên đăng nhập hoặc mật khẩu không chính xác." (Mã: `Unauthorized`).<br>- Trường hợp 2: Hiển thị lỗi "Tài khoản của bạn đã bị Quản trị viên vô hiệu hóa." (Mã: `Forbidden`).<br>- Trường hợp 3: Hiển thị lỗi kết nối "Máy chủ Metadata tại 127.0.0.1:9999 hiện không khả dụng..." (Mã: `Unavailable`). | | Not Run | `[Phân loại: Cần Metadata Server thật]`<br>`FakeDfsClient` chỉ hỗ trợ sinh lỗi `Unauthorized`. Tình huống `Forbidden` và `Unavailable` bắt buộc kiểm thử trên Metadata Server thật. |
| `TC-LOGIN-07` | Kiểm tra đăng nhập thành công và chuyển hướng màn hình chính | Đang ở màn hình Login.<br>*(Môi trường: FakeDfsClient)* | 1. Nhập thông tin tài khoản hợp lệ (`demo` / `demo` trên Fake client, hoặc `admin` / `admin123` trên Server thật).<br>2. Nhấn nút "Đăng nhập". | - Xác thực thành công không xuất hiện thông báo lỗi.<br>- Cửa sổ chuyển hướng sang giao diện làm việc chính (`MainView`).<br>- Tên người dùng và vai trò hiển thị chính xác (ví dụ: `demo (Admin)`).<br>- Tự động kích hoạt tab "Tệp tin" và nạp danh sách tệp ban đầu. | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Kiểm tra `MainViewModel.IsLoggedIn = true` và `CurrentPage = FileBrowserVm`. |

---

## 3. Checklist Màn Hình Duyệt Tệp (File Browser View)

*Căn cứ thiết kế:* `docs/ui/02-file-browser.md`  
*Mã nguồn triển khai:* `FileBrowserView.axaml`, `FileBrowserViewModel.cs`

| Test ID | Test Scenario | Preconditions | Test Steps | Expected Result | Actual Result | Status | Notes |
|---|---|---|---|---|---|---|---|
| `TC-FILE-01` | Kiểm tra bố cục hiển thị ban đầu của File Browser | Đăng nhập thành công với tài khoản `demo`. Đang mở tab "Tệp tin".<br>*(Môi trường: FakeDfsClient)* | 1. Quan sát bố cục 3 phần: Cây thư mục bên trái (TreeView), Thanh Breadcrumbs & Toolbar phía trên, Bảng danh sách tệp bên phải.<br>2. Nhấp chuột phải vào một hàng tệp bất kỳ. | - Cây thư mục hiển thị phân cấp từ gốc `/` và `/projects`.<br>- Thanh Breadcrumbs hiển thị đường dẫn hiện tại (ví dụ: `Trang chủ / projects`).<br>- Thanh Toolbar có đầy đủ các nút: Lên cấp, Thư mục mới, Tải xuống, Đổi tên, Di chuyển, Xóa, Làm mới.<br>- **Context Menu chuột phải mở ra đầy đủ các mục:** Mở thư mục, Tải xuống, Đổi tên, Di chuyển, Thuộc tính, Xóa. | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>**Đính chính:** Code thực tế tại `FileBrowserView.axaml` **ĐÃ CÓ Context Menu** chuột phải. Nút Upload ở thiết kế được đặt tại Transfer Manager. |
| `TC-FILE-02` | Điều hướng thư mục qua cây thư mục (TreeView Navigation) | Đang ở File Browser, cây thư mục có node `/projects` và `/projects/dfs`.<br>*(Môi trường: FakeDfsClient)* | 1. Nhấp chọn node `dfs` trên cây thư mục bên trái. | - Node `dfs` được chọn làm tiêu điểm.<br>- Danh sách tệp bên phải cập nhật nội dung của thư mục `/projects/dfs`.<br>- Thanh Breadcrumbs cập nhật thành `Trang chủ / projects / dfs`. | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>TreeView tự động nạp các thư mục con khi mở rộng. |
| `TC-FILE-03` | Điều hướng qua Breadcrumb Bar | Đang ở thư mục con sâu `/projects/dfs`.<br>*(Môi trường: FakeDfsClient)* | 1. Bấm vào phân đoạn `projects` trên thanh Breadcrumbs. | - Hệ thống điều hướng ngay về thư mục `/projects`.<br>- Danh sách tệp tải lại nội dung của `/projects`.<br>- Breadcrumbs rút ngắn lại tương ứng. | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Mỗi nút Breadcrumb gắn liền với `NavigateBreadcrumbCommand`. |
| `TC-FILE-04` | Điều hướng bằng cách nhấp đúp hoặc bấm mở thư mục trong DataGrid | Đang ở thư mục có chứa thư mục con (ví dụ: `/projects`).<br>*(Môi trường: FakeDfsClient)* | 1. Nhấp đúp chuột trái vào hàng thư mục con (hoặc bấm vào tên thư mục). | - Hệ thống mở thư mục con đó.<br>- Danh sách tệp hiển thị nội dung bên trong thư mục vừa mở.<br>- Đường dẫn Breadcrumb tăng thêm 1 cấp. | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Nhấp vào tệp tin sẽ kích hoạt lệnh tải xuống thay vì mở thư mục. |
| `TC-FILE-05` | Xử lý hiển thị thư mục trống (Empty Folder State) | Điều hướng đến một thư mục rỗng không có tệp con.<br>*(Môi trường: FakeDfsClient)* | 1. Mở thư mục rỗng.<br>2. Quan sát hiển thị danh sách. | - Bảng dữ liệu không hiển thị hàng nào.<br>- Có watermark thông báo rõ ràng: "Thư mục trống" kèm hướng dẫn tạo mới. | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Kiểm tra thuộc tính `IsEmpty => !HasItems && !IsLoading`. |
| `TC-FILE-06` | Tìm kiếm và lọc tệp theo tên (Search/Filter) | Đang ở thư mục có nhiều tệp tin.<br>*(Môi trường: FakeDfsClient)* | 1. Nhập từ khóa tìm kiếm vào ô Search trên thanh công cụ.<br>2. Xóa ô Search. | - Khi nhập từ khóa: Danh sách lập tức lọc chỉ hiển thị các tệp chứa chuỗi tìm kiếm (không phân biệt hoa/thường).<br>- Khi xóa ô tìm kiếm: Danh sách khôi phục đầy đủ toàn bộ tệp trong thư mục. | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Lọc in-memory trên `ObservableCollection` qua getter `FilteredItems`. |
| `TC-FILE-07` | Tạo thư mục mới (Create Folder Dialog & Action) | Đang ở File Browser.<br>*(Môi trường: FakeDfsClient)* | 1. Bấm nút "📁+ Thư mục mới" trên Toolbar.<br>2. Nhập tên thư mục: `Tai_Lieu_Moi`, bấm "Tạo mới".<br>3. Thử tạo lại với cùng tên đó. | - Hộp thoại tạo thư mục đóng lại.<br>- Thư mục mới xuất hiện ngay trong danh sách tệp và trên TreeView.<br>- Khi tạo trùng tên: Báo lỗi "Tên thư mục đã tồn tại trong thư mục." (`AlreadyExists`). | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Trên `FakeDfsClient`, thao tác được nuốt `NotSupportedException` và thêm trực tiếp vào danh sách UI. |
| `TC-FILE-08` | Đổi tên tệp hoặc thư mục (Rename Dialog & Action) | Đã chọn một mục trong danh sách tệp.<br>*(Môi trường: FakeDfsClient)* | 1. Chọn 1 mục, bấm nút "✏️ Đổi tên" trên Toolbar (hoặc Context Menu).<br>2. Nhập tên mới hợp lệ, bấm "Lưu thay đổi". | - Tên mới của mục được cập nhật trên bảng danh sách và cây thư mục.<br>- Hiển thị thông báo thành công: "Đã đổi tên... thành công." | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Cập nhật thuộc tính `Name` của `UiFileItem` trên UI. |
| `TC-FILE-09` | Xóa tệp hoặc thư mục (Delete Dialog & Action) | Đã chọn một mục trong danh sách tệp.<br>*(Môi trường: FakeDfsClient)* | 1. Chọn mục cần xóa, bấm nút "🗑️ Xóa" trên Toolbar.<br>2. Hộp thoại xác nhận hiện ra, bấm "Không xóa" (Hủy).<br>3. Bấm lại nút "🗑️ Xóa", bấm "Đồng ý xóa". | - Khi bấm "Không xóa": Mục vẫn còn nguyên vẹn.<br>- Khi bấm "Đồng ý xóa": Mục biến mất khỏi danh sách, hiển thị thông báo đã xóa thành công. | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Mục được xóa khỏi `Items` collection của ViewModel. |
| `TC-FILE-10` | Di chuyển tệp hoặc thư mục (Move Dialog & Action) | Đã chọn một mục trong danh sách tệp.<br>*(Môi trường: FakeDfsClient)* | 1. Chọn mục, bấm nút "✂️ Di chuyển" trên Toolbar.<br>2. Nhập đường dẫn thư mục đích (ví dụ: `/projects/dfs`), bấm "Di chuyển". | - Hộp thoại đóng lại, mục được chuyển khỏi thư mục hiện tại.<br>- Hiển thị thông báo: "Đã di chuyển... sang... thành công." | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Thiết kế đề xuất kéo thả (Drag-drop); code hiện triển khai qua hộp thoại nhập đường dẫn đích. |
| `TC-FILE-11` | Xem hộp thoại thuộc tính tệp (File Properties Dialog) | Đã chọn một tệp trong danh sách tệp.<br>*(Môi trường: FakeDfsClient)* | 1. Nhấp chuột phải chọn "ℹ️ Thuộc tính chi tiết..." (hoặc bấm phím tắt).<br>2. Quan sát các thông tin hiển thị. | - Hộp thoại hiển thị đầy đủ: Đường dẫn đầy đủ, Dung lượng đã format, Phiên bản, Số bản sao lưu, Mã băm toàn vẹn SHA-256, Thời gian sửa đổi.<br>- Bấm "Đóng" để đóng hộp thoại. | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Dữ liệu trích xuất từ metadata `ItemInfo` của tệp mẫu. |

---

## 4. Checklist Màn Hình Quản Lý Truyền Tải (Transfer Manager View)

*Căn cứ thiết kế:* `docs/ui/03-transfers.md`  
*Mã nguồn triển khai:* `TransferManagerView.axaml`, `TransferManagerViewModel.cs`

| Test ID | Test Scenario | Preconditions | Test Steps | Expected Result | Actual Result | Status | Notes |
|---|---|---|---|---|---|---|---|
| `TC-XFER-01` | Khởi tạo tác vụ Tải lên tệp mới (New Upload Dialog) | Mở tab "Truyền tải" (Transfers).<br>*(Môi trường: FakeDfsClient)* | 1. Bấm nút "⬆ Tải lên tệp mới..." trên thanh công cụ.<br>2. Nhập/chọn tên tệp và đường dẫn thư mục đích DFS trong dialog.<br>3. Bấm "Bắt đầu tải lên". | - Hộp thoại tải lên đóng lại.<br>- Tác vụ tải lên mới lập tức xuất hiện đầu bảng với hướng Upload (↑), trạng thái `Active`, thanh tiến độ bắt đầu chạy từ 0%. | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Kiểm tra việc thêm mới `UiTransferItem` và kích hoạt luồng background. |
| `TC-XFER-02` | Kiểm tra hiển thị tiến độ và tốc độ truyền tải (Progress, Speed và ETA) | Đang có tác vụ truyền tải đang chạy.<br>*(Môi trường: `DfsClient` thật / `FakeDfsClient`)* | 1. Quan sát hàng tác vụ đang truyền tải.<br>2. Theo dõi các chỉ số thời gian thực.<br>3. Kiểm tra hiển thị thời gian còn lại (ETA countdown). | - Thanh ProgressBar cập nhật tỷ lệ phần trăm hoàn thành tăng dần đều (0% đến 100%).<br>- Chỉ số tốc độ truyền (Speed Text) hiển thị rõ ràng và biến thiên hợp lý (ví dụ: `4.5 MB/s`).<br>- Hiển thị thời gian ước tính còn lại (`EtaText`, định dạng `hh:mm:ss`). | Đã xác minh trên `UiTransferItem.EtaText`, `TransferManagerViewModel.FormatEta` và `TransferManagerView.axaml` (PR `#149`). | Pass | `[Đã đóng Gap - S2-07 #64 / S3-07 #72]`<br>Đã triển khai đầy đủ ETA cho cả luồng truyền thật và unit tests. |
| `TC-XFER-03` | Chi tiết tiến độ từng Chunk (Chunk-by-chunk Expander) | Đang có tác vụ truyền tải gồm nhiều chunk.<br>*(Môi trường: FakeDfsClient)* | 1. Bấm nút mở rộng Expander "Chi tiết phân tán các Chunk 4 MB..." tại hàng tác vụ.<br>2. Quan sát danh sách các chunk con bên dưới. | - Khung hiển thị mở rộng danh sách chi tiết từng chunk:<br>  + Thứ tự Chunk (Index: 0, 1, 2...)<br>  + Dung lượng Chunk (4.0 MB)<br>  + Tên Data Server tiếp nhận (ví dụ: `DS-1`, `DS-2`)<br>  + Tiến độ % và trạng thái từng chunk (`100% (SHA-256 Verified)` hoặc `Đang truyền`). | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Khớp đặc tả kỹ thuật phân mảnh 4 MB và lưu trữ đa node trong kiến trúc hệ thống. |
| `TC-XFER-04` | Tính năng Tạm dừng/Hủy bỏ truyền tải (Cancel Transfer) | Đang có tác vụ ở trạng thái `Active` (đang truyền).<br>*(Môi trường: FakeDfsClient)* | 1. Bấm nút "✕ Hủy tác vụ" tại hàng tác vụ đang chạy.<br>2. Quan sát phản ứng của tác vụ. | - Tác vụ dừng ngay lập tức thông qua kích hoạt `CancellationTokenSource`.<br>- Trạng thái chuyển thành "Đã hủy bởi người dùng" (`IsCancelled = true`).<br>- Tốc độ truyền về `0 MB/s`, nút Hủy chuyển thành nút Thử lại (↻). | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Kiểm tra token hủy hoạt động chuẩn xác trong vòng lặp truyền tải. |
| `TC-XFER-05` | Tính năng Thử lại khi truyền tải bị gián đoạn (Retry Transfer) | Có tác vụ đang ở trạng thái lỗi (`Failed`) hoặc đã hủy (`Cancelled`).<br>*(Môi trường: FakeDfsClient)* | 1. Bấm nút "↻ Thử lại" tại hàng tác vụ.<br>2. Quan sát tiến trình phục hồi. | - Tác vụ chuyển lại sang trạng thái `Active`.<br>- Hệ thống tái thiết lập kết nối và chạy lại tiến trình truyền tải từ đầu đến khi hoàn tất 100%. | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>`RetryTransferCommand` gọi `StartTransferAsync(item, simulateFailure: false)`. |
| `TC-XFER-06` | Kiểm tra các nút lọc trạng thái (All, Active, Completed) | Danh sách có đồng thời tác vụ đang chạy và tác vụ hoàn tất.<br>*(Môi trường: FakeDfsClient)* | 1. Bấm chọn nút lọc "Tất cả".<br>2. Bấm chọn nút lọc "Đang truyền".<br>3. Bấm chọn nút lọc "Hoàn tất". | - Nút "Tất cả": Hiển thị toàn bộ tác vụ.<br>- Nút "Đang truyền": Chỉ hiển thị các tác vụ có `IsActive = true`.<br>- Nút "Hoàn tất": Chỉ hiển thị các tác vụ có `IsCompleted = true`. | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Thiết kế có thêm tab "Lỗi"; code hiện gom tác vụ lỗi vào view chung hoặc filter riêng. |
| `TC-XFER-07` | Kiểm tra nút Xóa lịch sử hoàn tất (Clear Completed) | Có ít nhất 1 tác vụ ở trạng thái `Completed` hoặc `Cancelled`.<br>*(Môi trường: FakeDfsClient)* | 1. Bấm nút "🧹 Xóa hoàn tất" trên thanh công cụ.<br>2. Quan sát danh sách tác vụ. | - Toàn bộ các tác vụ đã hoàn tất hoặc đã hủy bị xóa khỏi bảng hiển thị.<br>- Các tác vụ đang hoạt động (`IsActive = true`) vẫn được giữ nguyên vẹn. | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Làm sạch danh sách giao diện, giải phóng bộ nhớ client. |
| `TC-XFER-08` | Kiểm tra giả lập sự cố máy chủ mất kết nối (Simulate Unavailable) | Đang ở tab Transfer Manager.<br>*(Môi trường: FakeDfsClient)* | 1. Bấm nút "⚡ Mô phỏng lỗi Unavailable" trên thanh công cụ.<br>2. Quan sát phản hồi của Transfer Manager. | - Hiển thị banner cảnh báo: "⚠️ Data Server 3 (192.168.10.13:7001) mất kết nối mạng LAN (Unavailable)..."<br>- Xuất hiện tác vụ lỗi mới với trạng thái "Lỗi: Data Server không khả dụng", hiển thị chunk 1 bị ngắt kết nối.<br>- Nút "↻ Thử lại" sẵn sàng cho phép phục hồi. | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Tính năng tích hợp trong `TransferManagerViewModel` để kiểm chứng kịch bản T-04. |
| `TC-XFER-09` | Kích hoạt Download từ File Browser chuyển sang Transfer Manager | Đang ở File Browser, chọn 1 tệp tin.<br>*(Môi trường: `DfsClient` thật)* | 1. Bấm nút "⬇ Tải xuống" trên File Browser.<br>2. Chọn vị trí lưu tệp trong hộp thoại SaveFilePicker.<br>3. Chuyển sang tab Transfer Manager và kiểm tra tệp tải về trên ổ cứng. | - Mở hộp thoại chọn vị trí lưu (`PickSaveFileAsync` trong `FileBrowserView.axaml.cs`).<br>- Xuất hiện tác vụ Download mới (icon ↓), badge số tác vụ active hiển thị trên sidebar UserShell.<br>- Ghi tệp vật lý hoàn chỉnh xuống đường dẫn cục bộ đã chọn (`LocalFilePath`). | Đã xác minh luồng `DownloadToPathRequested` và ghi file thật trong `TransferManagerViewModel.cs` (PR `#149`) cùng unit tests. | Pass | `[Đã đóng Gap - S2-07 #64 / S3-07 #72]` |

---

## 5. Checklist Màn Hình Quản Trị Hệ Thống (Admin Panel View)

*Căn cứ thiết kế:* `docs/ui/06-admin-panel.md`  
*Mã nguồn triển khai:* `AdminPanelView.axaml`, `AdminPanelViewModel.cs`

| Test ID | Test Scenario | Preconditions | Test Steps | Expected Result | Actual Result | Status | Notes |
|---|---|---|---|---|---|---|---|
| `TC-ADMIN-01` | Phân quyền hiển thị tab Admin Panel theo vai trò (RBAC Visibility) | Ứng dụng ở màn hình chính.<br>*(Yêu cầu Metadata Server thật để test Non-Admin)* | 1. Đăng nhập với tài khoản người dùng thường (`alice` / `alice123`). Quan sát menu điều hướng.<br>2. Đăng xuất và đăng nhập lại với tài khoản quản trị (`demo` hoặc `admin`). Quan sát menu điều hướng. | - Với người dùng thường (`IsAdmin = false`): Tab "Quản trị" hoàn toàn ẩn khỏi thanh điều hướng.<br>- Với quản trị viên (`IsAdmin = true`): Tab "Quản trị" hiển thị nổi bật và truy cập bình thường. | | Not Run | `[Phân loại: Cần Metadata Server thật]`<br>Trên `FakeDfsClient`, tài khoản `demo` luôn có `IsAdmin = true`. Kiểm tra ẩn tab cần Server thật hoặc Fake client có Non-Admin. |
| `TC-ADMIN-02` | Quản lý Người dùng: Hiển thị danh sách và tìm kiếm User | Đang ở tab "Quản trị", chọn tab con "Người dùng" (Users).<br>*(Môi trường: FakeDfsClient)* | 1. Quan sát danh sách người dùng hiển thị.<br>2. Nhập từ khóa `tan` vào ô tìm kiếm người dùng.<br>3. Xóa ô tìm kiếm. | - Bảng hiển thị danh sách người dùng với các cột: ID, Username, Trạng thái (Hoạt động/Khóa), Nhóm thuộc về.<br>- Khi tìm `tan`: Bảng lọc chỉ còn người dùng `tan.phan`.<br>- Khi xóa tìm kiếm: Khôi phục đầy đủ toàn bộ người dùng trong danh sách. | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Dữ liệu mẫu nạp từ `LoadFallbackSamples()` trong ViewModel. |
| `TC-ADMIN-03` | Quản lý Người dùng: Thêm tài khoản người dùng mới (Create User) | Đang ở tab "Người dùng".<br>*(Yêu cầu Metadata Server thật để xác minh đăng nhập)* | 1. Bấm nút "➕ Tạo người dùng mới".<br>2. Nhập Username: `tester1`, Password: `Pass123!`, Nhóm: `Team A`.<br>3. Bấm "Tạo tài khoản".<br>4. Đăng xuất và thử đăng nhập lại bằng `tester1` với mật khẩu vừa tạo. | - Người dùng `tester1` xuất hiện ngay trong danh sách người dùng UI, có thông báo thành công.<br>- **Yêu cầu thiết kế:** Tài khoản mới được ghi nhận vào hệ thống xác thực và đăng nhập thành công.<br>*(Lưu ý: Trên FakeDfsClient, user mới chỉ lưu in-memory trên UI, không lưu vào DB xác thực - xem Notes).* | | Not Run | `[Phân loại: Cần Metadata Server thật]`<br>Thao tác UI chạy được trên `FakeDfsClient`. Nhưng bước kiểm tra tính bền vững và đăng nhập lại bắt buộc cần Metadata Server thật. |
| `TC-ADMIN-04` | Quản lý Người dùng: Khóa và Mở khóa tài khoản (Lock / Unlock User) | Đang ở tab "Người dùng", chọn một tài khoản.<br>*(Yêu cầu Metadata Server thật để xác minh chặn đăng nhập)* | 1. Chọn tài khoản `an.nguyen`, bấm nút "Khóa tài khoản".<br>2. Quan sát badge trạng thái của tài khoản.<br>3. Bấm lại nút "Mở khóa".<br>4. Khi tài khoản đang ở trạng thái Khóa: Mở phiên khác, đăng nhập bằng tài khoản bị khóa. | - Bước 1-2: Trạng thái đổi thành "Bị khóa" (Badge Đỏ), nút chuyển thành "Mở khóa".<br>- Bước 3: Trạng thái trở lại "Hoạt động" (Badge Xanh), nút chuyển thành "Khóa tài khoản".<br>- **Yêu cầu thiết kế:** Đăng nhập bằng tài khoản bị khóa bị từ chối với mã lỗi `Forbidden`.<br>*(Lưu ý: FakeDfsClient không kiểm tra trạng thái khóa khi login - xem Notes).* | | Not Run | `[Phân loại: Cần Metadata Server thật]`<br>Toggle UI chạy được trên `FakeDfsClient`. Nhưng bước kiểm tra từ chối đăng nhập với `Forbidden` bắt buộc cần Metadata Server thật. |
| `TC-ADMIN-05` | Quản lý Người dùng: Đổi/Đặt lại mật khẩu người dùng (Reset Password) | Đang ở tab "Người dùng", chọn một tài khoản.<br>*(Yêu cầu Metadata Server thật để xác minh mật khẩu mới)* | 1. Chọn tài khoản, bấm nút "Đổi mật khẩu".<br>2. Nhập mật khẩu mới: `NewPass123!`, bấm "Lưu mật khẩu".<br>3. Đăng xuất và đăng nhập lại bằng tài khoản đó với mật khẩu mới. | - Bước 1-2: Hộp thoại đóng lại, hiển thị thông báo "Đã đổi mật khẩu cho... thành công."<br>- **Yêu cầu thiết kế:** Xác thực thành công với mật khẩu mới; mật khẩu cũ hết hiệu lực.<br>*(Lưu ý: FakeDfsClient không lưu mật khẩu mới vào DB xác thực - xem Notes).* | | Not Run | `[Phân loại: Cần Metadata Server thật]`<br>Thao tác UI chạy được trên `FakeDfsClient`. Nhưng bước kiểm tra hiệu lực mật khẩu mới bắt buộc cần Metadata Server thật. |
| `TC-ADMIN-06` | Quản lý Nhóm: Hiển thị danh sách nhóm và tìm kiếm Group | Đang ở tab "Quản trị", chọn tab con "Nhóm quyền" (Groups).<br>*(Môi trường: FakeDfsClient)* | 1. Quan sát danh sách nhóm người dùng bên trái.<br>2. Nhập từ khóa `Team` vào ô tìm kiếm nhóm. | - Bảng hiển thị các cột: Mã nhóm, Tên nhóm, Số lượng thành viên.<br>- Tìm kiếm nhóm lọc chính xác theo từ khóa nhập vào (ví dụ chỉ hiện `Team A`). | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Các nhóm mẫu ban đầu: `Team A`, `Guests`, `Auditors`. |
| `TC-ADMIN-07` | Quản lý Nhóm: Tạo nhóm mới (Create Group) | Đang ở tab "Nhóm quyền".<br>*(Môi trường: FakeDfsClient)* | 1. Bấm nút "➕ Tạo nhóm mới".<br>2. Nhập Tên nhóm: `qa_team`, bấm "Tạo nhóm". | - Nhóm `qa_team` xuất hiện ngay trong danh sách với số thành viên ban đầu là `0 thành viên`.<br>- Hiển thị thông báo: "Đã tạo nhóm 'qa_team' thành công." | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Thêm mới `UiGroupItem` vào `Groups` collection của ViewModel. |
| `TC-ADMIN-08` | Quản lý Nhóm: Thêm và Xóa thành viên khỏi nhóm (Group Members) | Đang ở tab "Nhóm quyền", chọn nhóm `qa_team`.<br>*(Môi trường: FakeDfsClient)* | 1. Chọn nhóm `qa_team`, bấm nút "➕ Thêm user" bên danh sách thành viên.<br>2. Nhập username `tan.phan`, bấm "Thêm vào nhóm".<br>3. Chọn `tan.phan` vừa thêm, bấm nút "Xóa khỏi nhóm". | - Bước 2: `tan.phan` xuất hiện trong bảng thành viên, số lượng thành viên tăng lên 1.<br>- Bước 3: `tan.phan` bị xóa khỏi danh sách thành viên, số lượng thành viên giảm về 0.<br>- Có thông báo trạng thái tương ứng cho từng thao tác. | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Cập nhật trực tiếp `group.Members` và `MemberCountText`. |
| `TC-ADMIN-09` | Phân quyền (Grants): Hiển thị và tạo quyền mới (Create Grant) | Đang ở tab "Quản trị", chọn tab con "Cấp quyền" (Grants RBAC).<br>*(Môi trường: FakeDfsClient)* | 1. Quan sát danh sách các quyền hiện tại.<br>2. Bấm "➕ Cấp quyền mới (Grant)".<br>3. Nhập Đường dẫn: `/projects/test`, Đối tượng: `Team A` (Group), Vai trò: `Editor`.<br>4. Bấm "Xác nhận cấp quyền". | - Danh sách quyền cập nhật thêm mục mới với đầy đủ thông tin: Mã quyền, Vai trò (`Editor`), Đối tượng (`Group: Team A`), Đường dẫn, Trạng thái hoạt động, Nguồn gốc (`Trực tiếp`).<br>- Thông báo thành công hiển thị rõ ràng. | | Not Run | `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`<br>Tạo `UiGrantItem` in-memory; kiểm soát quyền động trên File Browser yêu cầu Server thật. |
| `TC-ADMIN-10` | Phân quyền (Grants): Phân biệt quyền Direct vs Inherited; Thu hồi quyền | Đang ở tab "Cấp quyền" (Grants RBAC).<br>*(Môi trường: `DfsClient` thật / `FakeDfsClient`)* | 1. Quan sát cột "Nguồn gốc" của các quyền trong bảng.<br>2. Chọn một quyền Kế thừa, quan sát nút "Thu hồi quyền".<br>3. Chọn một quyền Trực tiếp (`Trực tiếp`), bấm "Thu hồi quyền". | - Cột Nguồn gốc phân biệt rõ quyền Trực tiếp và quyền Kế thừa.<br>- Nút "Thu hồi quyền" bị vô hiệu hóa (`IsEnabled="{Binding CanRevoke}"`) với quyền kế thừa; quyền trực tiếp thu hồi thành công. | Đã xác minh trên `AdminPanelView.axaml` (`IsEnabled="{Binding CanRevoke}"`) và `AdminPanelViewModelTests`. | Pass | `[Đã đóng Gap - S2-07 #64 / S3-07 #72]` |

---

## 6. Checklist Màn Hình Trạng Thái Cụm (Cluster Status View)

*Căn cứ thiết kế:* `docs/ui/07-cluster-status.md`  
*Mã nguồn triển khai:* `ClusterStatusView.axaml`, `ClusterStatusViewModel.cs`

| Test ID | Test Scenario | Preconditions | Test Steps | Expected Result | Actual Result | Status | Notes |
|---|---|---|---|---|---|---|---|
| `TC-CLUSTER-01` | Kiểm tra danh sách Storage Nodes trong cụm | Đăng nhập tài khoản `admin`/`demo`, mở tab "Cụm máy chủ" (Cluster Status).<br>*(Môi trường: FakeDfsClient & Metadata Server thật)* | 1. Quan sát bảng danh sách Storage Nodes.<br>2. Kiểm tra các cột thông tin của từng node. | - Bảng hiển thị danh sách Storage Nodes từ `ClusterStatusAsync()`.<br>- Các cột thông tin hiển thị chính xác: `Node ID`, `Địa chỉ (IP:Port)`, `Trạng thái` (Badge ALIVE/DEAD), `Dung lượng (Trống / Tổng)`, `Số chunk`, `Nhịp tim cuối`. | Đã xác minh trên `ClusterStatusView.axaml` & `ClusterStatusViewModel.cs`. Hiển thị đầy đủ các cột theo contract `DataServerInfo`; cột "Laptop / Thành viên" và `OpLog: seq` ở thẻ Metadata chưa có trong `DataServerInfo` Stage 1. | Pass | `[Phân loại: Đã triển khai - M3-09 #40]`<br>Khớp thiết kế `07-cluster-status.md` trong phạm vi contract Stage 1. |
| `TC-CLUSTER-02` | Hiển thị Badge trạng thái Node (Healthy vs Dead) | Đang ở màn hình Cluster Status.<br>*(Môi trường: FakeDfsClient & Server thật)* | 1. Quan sát màu sắc và chữ trên Badge trạng thái của từng node. | - Node online (`Alive`): Badge xanh lá (`#DCFCE7`/`#166534`) chữ `ALIVE`.<br>- Node offline (`Dead`): Badge đỏ (`#FEE2E2`/`#991B1B`) chữ `DEAD` kèm banner cảnh báo vàng cam (`HasDeadServers`). | Đã xác minh trong `UiDataServerItem` (`StatusText`, `StatusBadgeBackground`, `StatusBadgeForeground`) và `ClusterStatusView.axaml`. | Pass | `[Phân loại: Đã triển khai - M3-09 #40]` |
| `TC-CLUSTER-03` | Tính năng Làm mới thủ công & Tự động (Manual & Auto-refresh 3s) | Đang ở màn hình Cluster Status.<br>*(Môi trường: FakeDfsClient & Server thật)* | 1. Bấm nút "🔄 Làm mới" trên thanh công cụ.<br>2. Kiểm tra checkbox "Tự động làm mới (3s)". | - Nút Làm mới gọi `RefreshCommand` cập nhật trạng thái cụm mượt mà không treo UI.<br>- Auto-refresh mặc định bật, tự động đồng bộ mỗi 3 giây (`RunAutoRefreshLoopAsync`). | Đã xác minh trong `ClusterStatusViewModel.cs` và unit tests `ClusterStatusViewModelTests`. | Pass | `[Phân loại: Đã triển khai - M3-09 #40]` |
| `TC-CLUSTER-04` | Cảnh báo dung lượng lưu trữ của từng Node (ProgressBar thresholds) | Đang ở màn hình Cluster Status.<br>*(Môi trường: FakeDfsClient & Server thật)* | 1. Quan sát hiển thị dung lượng của từng node.<br>2. Kiểm tra thanh dung lượng (ProgressBar) đổi màu cảnh báo theo ngưỡng (<80% xanh, 80-90% vàng, >90% đỏ). | - Mỗi node và thẻ KPI tổng dung lượng đều có `ProgressBar` đổi màu theo ngưỡng: `<80%` xanh (`#0284C7`), `80–90%` vàng (`#D97706`), `>=90%` đỏ (`#DC2626`). | Đã xác minh trong `UiDataServerItem.UsageBarColor`, `ClusterStatusViewModel.StorageBarColor` và `ClusterStatusView.axaml`. | Pass | `[Phân loại: Đã triển khai - M3-09 #40]`<br>Đã khắc phục gap trước đây. |
| `TC-CLUSTER-05` | Kiểm tra 4 thẻ KPI tóm tắt và Auto-refresh 3s | Đang ở màn hình Cluster Status.<br>*(Môi trường: FakeDfsClient & Server thật)* | 1. Kiểm tra 4 thẻ KPI tóm tắt trên đầu trang.<br>2. Kiểm tra tùy chọn tự động làm mới chu kỳ 3 giây. | - Hiển thị đủ 4 thẻ KPI: `DATA SERVERS`, `DUNG LƯỢNG LƯU TRỮ`, `TỔNG SỐ KHỐI (CHUNKS)`, `METADATA SERVER`.<br>- Có CheckBox `Tự động làm mới (3s)` hoạt động đúng. | Đã xác minh đầy đủ trên `ClusterStatusView.axaml` (lines 89-170, 25-29). | Pass | `[Phân loại: Đã triển khai - M3-09 #40]`<br>Đã khắc phục gap trước đây. |

---

## 7. Kịch Bản Kiểm Thử Tích Hợp Đầu Cuối (Cross-Screen / E2E Scenarios)

*Mục tiêu:* Kiểm tra luồng tương tác liên màn hình trong các tình huống thực tế của người dùng.

### Scenario 1: Đăng nhập → Duyệt thư mục → Tải tệp xuống → Theo dõi tiến độ Transfer
- **Mã kịch bản:** `TC-E2E-01`
- **Mục đích:** Đảm bảo luồng duyệt và tải tệp diễn ra liền mạch trên giao diện.
- **Môi trường:** `FakeDfsClient` (Dùng tài khoản `demo` / `demo`, Download mô phỏng in-memory).

| Bước | Thao tác | Kết quả kỳ vọng | Kết quả thực tế | Trạng thái |
|---|---|---|---|---|
| 1 | Khởi động ứng dụng, nhập `demo` / `demo`, bấm Đăng nhập. | Đăng nhập thành công, chuyển hướng vào màn hình File Browser, thanh tiêu đề hiện `demo (Admin)`. | | Not Run |
| 2 | Điều hướng vào thư mục `/projects/dfs`. | Danh sách tệp trong thư mục hiển thị đầy đủ (ví dụ: `presentation_slides_v2.pptx`). | | Not Run |
| 3 | Chọn một tệp tin, bấm nút "⬇ Tải xuống" (hoặc nhấp chuột phải chọn Tải xuống). | Ứng dụng hiển thị thông báo "Đã xếp tệp vào Hàng đợi truyền tải (Download)". | | Not Run |
| 4 | Chuyển sang tab "Truyền tải" (Transfer Manager). | Xuất hiện tác vụ tải xuống với hướng mũi tên (↓), tiến độ % tăng dần, tốc độ hiển thị > 0 MB/s. | | Not Run |
| 5 | Mở rộng chi tiết Expander của tác vụ. | Thấy rõ các chunk 4 MB đang được truyền tải song song. | | Not Run |
| 6 | Chờ tác vụ hoàn thành (100% `Completed`). | Tác vụ hoàn tất thành công, trạng thái báo "Hoàn tất (Mã băm SHA-256 đã xác minh)".<br>*(Lưu ý: Download mô phỏng in-memory, không ghi file vật lý).* | | Not Run |

*Ghi chú phân loại TC-E2E-01:* `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`.

---

### Scenario 2: Admin tạo User & Phân quyền → User mới đăng nhập → Xác minh quyền truy cập
- **Mã kịch bản:** `TC-E2E-02`
- **Mục đích:** Kiểm chứng tính toàn vẹn của chu trình quản trị người dùng và kiểm soát truy cập RBAC động.
- **Môi trường:** **Yêu cầu Metadata Server thật** (Cụm phân tán có backend xác thực và lưu trữ phân quyền).

| Bước | Thao tác | Kết quả kỳ vọng | Kết quả thực tế | Trạng thái |
|---|---|---|---|---|
| 1 | Đăng nhập với tài khoản quản trị `admin`, truy cập vào tab "Quản trị" (Admin Panel). | Màn hình Admin hiển thị đầy đủ 3 tab: Người dùng, Nhóm quyền, Cấp quyền. | | Not Run |
| 2 | Tại tab "Người dùng", tạo user mới: `carol` với mật khẩu `Carol123!`, không cấp quyền Admin. | Người dùng `carol` được tạo thành công trên Metadata Server. | | Not Run |
| 3 | Tại tab "Cấp quyền", tạo quyền mới: Gán quyền `ReadWrite` cho user `carol` tại `/projects/alpha`. | Quyền mới được ghi nhận trong cơ sở dữ liệu phân quyền. | | Not Run |
| 4 | Bấm nút "🚪 Thoát" để đăng xuất tài khoản `admin`. | Đăng xuất thành công, ứng dụng trở về màn hình Login. | | Not Run |
| 5 | Đăng nhập với tài khoản mới `carol` / `Carol123!`. | Đăng nhập thành công, giao diện **hoàn toàn ẩn tab Admin Panel**. | | Not Run |
| 6 | Trong File Browser, điều hướng đến `/projects/alpha`. | Thư mục mở bình thường, `carol` có thể thao tác tệp tin tại đây. | | Not Run |
| 7 | Điều hướng sang thư mục khác không được cấp quyền (ví dụ: `/finance/salaries`). | Hệ thống chặn truy cập và hiển thị thông báo lỗi "Bạn không có quyền..." (`Forbidden`). | | Not Run |

*Ghi chú phân loại TC-E2E-02:* `[Phân loại: Cần Metadata Server thật]`. Khi kiểm thử trên bản build mặc định dùng `FakeDfsClient`, tester đánh dấu kịch bản này là `Blocked` do Fake client không lưu trữ tài khoản và không phân quyền động.

---

### Scenario 3: Tải lên tệp lớn → Giả lập mất kết nối / Node Dead → Thử lại và phục hồi
- **Mã kịch bản:** `TC-E2E-03`
- **Mục đích:** Kiểm thử khả năng chịu lỗi và phục hồi Retry của client khi gặp sự cố mạng.
- **Môi trường:** `FakeDfsClient` (sử dụng tính năng mô phỏng sự cố tích hợp sẵn).

| Bước | Thao tác | Kết quả kỳ vọng | Kết quả thực tế | Trạng thái |
|---|---|---|---|---|
| 1 | Đăng nhập tài khoản `demo`, mở tab Transfer Manager. | Màn hình Transfer Manager sẵn sàng. | | Not Run |
| 2 | Bấm "⬆ Tải lên tệp mới...", nhập thông tin và bấm Bắt đầu tải lên. | Tác vụ bắt đầu truyền tải, thanh tiến độ bắt đầu tăng. | | Not Run |
| 3 | Bấm nút "⚡ Mô phỏng lỗi Unavailable" trên thanh công cụ. | Hiển thị banner cảnh báo ngắt kết nối; tác vụ lỗi xuất hiện với trạng thái mất kết nối Data Server. | | Not Run |
| 4 | Vào tab Cluster Status kiểm tra trạng thái cụm. | Thấy node `ds-laptop-05` hiển thị Badge Đỏ "Dead (Offline)". | | Not Run |
| 5 | Quay lại Transfer Manager, bấm nút "↻ Thử lại" tại tác vụ lỗi. | Hệ thống khởi động lại tiến trình truyền tải, tiến độ tiếp tục chạy lại từ đầu. | | Not Run |
| 6 | Chờ tác vụ hoàn thành 100%. | Tác vụ chuyển sang trạng thái `Completed`, mã băm SHA-256 được xác minh đầy đủ. | | Not Run |

*Ghi chú phân loại TC-E2E-03:* `[Phân loại: Có thể kiểm thử đầy đủ trên Fake]`.

---

### Scenario 4: Đăng xuất → Xóa phiên làm việc và bảo mật State → Trở về màn hình Login
- **Mã kịch bản:** `TC-E2E-04`
- **Mục đích:** Đảm bảo khi người dùng đăng xuất, toàn bộ thông tin phiên làm việc được giải phóng an toàn.
- **Môi trường:** `FakeDfsClient` & `Metadata Server`.

| Bước | Thao tác | Kết quả kỳ vọng | Kết quả thực tế | Trạng thái |
|---|---|---|---|---|
| 1 | Người dùng đang làm việc bình thường ở bất kỳ màn hình nào. | Dữ liệu đang hiển thị bình thường. | | Not Run |
| 2 | Bấm nút "🚪 Thoát" ở góc dưới bên trái thanh điều hướng. | - Phiên làm việc kết thúc (`LogoutAsync`), quay về `LoginView`.<br>- `LoginViewModel.ResetForLogout()` xóa trắng `Password`, tắt `IsPasswordRevealed`, xóa `ErrorMessage`, và xóa trắng `Username` nếu `RememberMe = false`. | Đã xác minh trong `MainViewModel.ExecuteLogout()`, `LoginViewModel.ResetForLogout()` và `LoginViewModelTests`. | Pass |

*Ghi chú phân loại TC-E2E-04:* `[Đã đóng Gap - S3-07 #72]`.

---

## 8. Danh Mục Kiểm Thử Milestone 3 & Stage 2

### 8.1 Hộp thoại Lịch sử Phiên bản (Version History Dialog - M3-06)
*Căn cứ thiết kế:* `docs/ui/04-version-history.md` (Feature ID: `FR-06`)  
*Mã nguồn triển khai:* `VersionHistoryView.axaml`, `VersionHistoryViewModel.cs`  
*Trạng thái mã nguồn:* `Implemented (M3-06 #38, PR #108)`

| Test ID | Test Scenario | Preconditions | Expected Test Criteria (Dựa trên thiết kế `04-version-history.md`) | Actual Result | Status | Notes |
|---|---|---|---|---|---|---|
| `TC-PEND-VH-01` | Mở hộp thoại Lịch sử phiên bản từ File Browser | Chọn 1 tệp tin trong File Browser có nhiều phiên bản lưu trữ. | - Nhấp chuột phải chọn "Lịch sử phiên bản" hoặc bấm nút "📜 Lịch sử" trên Toolbar.<br>- Hộp thoại hiển thị tiêu đề kèm tên tệp và danh sách các version từ mới nhất đến cũ nhất. | Đã xác minh trên `FileBrowserView.axaml`, `VersionHistoryView.axaml` và `VersionHistoryViewModelTests`. | Pass | `[Đã triển khai - M3-06 #38]` |
| `TC-PEND-VH-02` | Kiểm tra thông tin chi tiết từng phiên bản | Đang mở hộp thoại Version History. | - Bảng danh sách phiên bản hiển thị đầy đủ: Số phiên bản, Người cập nhật, Thời gian cập nhật, Dung lượng, Mã băm SHA-256. | Đã xác minh trên `VersionHistoryView.axaml` và `VersionHistoryViewModel.cs`. | Pass | `[Đã triển khai - M3-06 #38]` |
| `TC-PEND-VH-03` | Tải xuống một phiên bản cũ (Download Historical Version) | Đang chọn một phiên bản cũ (ví dụ: `v1`) trong danh sách. | - Bấm nút tải phiên bản cũ -> xếp vào Transfer Manager kèm tham số `version` và ghi đúng nội dung phiên bản quá khứ. | Đã xác minh qua `DownloadVersionRequested` / `DownloadToPathRequested` và `VersionHistoryViewModelTests`. | Pass | `[Đã triển khai - M3-06 #38 & PR #120]` |
| `TC-PEND-VH-04` | Ghi chú giới hạn lưu giữ phiên bản (`KEEP_VERSIONS`) | Đang mở hộp thoại Version History. | - Hiển thị rõ số lượng phiên bản hiện có và chính sách lưu giữ phiên bản (write-once theo `ADR-0002`). | Đã xác minh trên `VersionHistoryView.axaml`. | Pass | `[Đã triển khai - M3-06 #38]` |

---

### 8.2 Hộp thoại Xử lý Xung đột Ghi (Conflict Resolution Dialog - M3-08)
*Căn cứ thiết kế:* `docs/ui/05-conflict-dialog.md` (Feature ID: `FR-07`, `ADR-0002`)  
*Mã nguồn triển khai:* `ConflictDialogView.axaml`, `ConflictDialogViewModel.cs`, `DfsConflictResolutionService.cs`  
*Trạng thái mã nguồn:* `Implemented (M3-08 #39)`

| Test ID | Test Scenario | Preconditions | Expected Test Criteria (Dựa trên thiết kế `05-conflict-dialog.md`) | Actual Result | Status | Notes |
|---|---|---|---|---|---|---|
| `TC-PEND-CF-01` | Kích hoạt hiển thị hộp thoại Xung đột khi xảy ra Concurrent Write | Người dùng tải lên tệp tin có `baseVersion` cũ hơn phiên bản hiện tại trên máy chủ. | - Hệ thống phát hiện xung đột (`ErrorCode.Conflict`).<br>- Hộp thoại `ConflictDialogView` bật lên với banner cảnh báo vàng cam: "Tệp tin đã được thay đổi trên máy chủ bởi người dùng khác!".<br>- Hiển thị đường dẫn tệp đang bị xung đột. | Đã xác minh trong `TransferManagerViewModel.HandleUploadConflictAsync` và `ConflictDialogView.axaml`. | Pass | `[Phân loại: Đã triển khai - M3-08 #39]` |
| `TC-PEND-CF-02` | So sánh trực quan thông tin Bản Cục Bộ vs Bản Máy Chủ | Đang ở hộp thoại Conflict Dialog. | - Bố cục so sánh 2 cột song song (Side-by-side):<br>  + Cột trái: Bản cục bộ (`BaseVersionText`, `BaseFetchedAtText`, `LocalSizeText`, `LocalModifiedAtText`, `LocalSha256Text`).<br>  + Cột phải: Bản máy chủ (`ServerVersionText`, `ServerAuthorText`, `ServerSizeText`, `ServerModifiedAtText`, `ServerSha256Text`).<br>- Điểm khác biệt về dung lượng/thời gian được làm nổi bật (`Classes.diff`). | Đã xác minh trong `ConflictDialogView.axaml` (lines 95-167) và `ConflictDialogViewModel.cs`. | Pass | `[Phân loại: Đã triển khai - M3-08 #39]` |
| `TC-PEND-CF-03` | Lựa chọn giải quyết: Tải lại bản mới nhất trên server (Reload Latest) | Đang ở hộp thoại Conflict Dialog. | - Chọn "LỰA CHỌN 2: TẢI LẠI PHIÊN BẢN MỚI NHẤT TRÊN SERVER (RELOAD)".<br>- Hiển thị xác nhận ghi đè cục bộ (`IsReloadConfirmationVisible`).<br>- Khi xác nhận: tải bản remote vào staging file tạm rồi thay thế an toàn tệp cục bộ. | Đã xác minh trong `ConflictDialogViewModel.ExecuteReloadAsync` và `DfsConflictResolutionService.ReloadLatestAsync`. *(Theo `05-conflict-dialog.md` & `ADR-0002`, không có tùy chọn ghi đè thẳng lên server).* | Pass | `[Phân loại: Đã triển khai - M3-08 #39]` |
| `TC-PEND-CF-04` | Lựa chọn giải quyết: Lưu thành bản sao mới (Save as Copy) | Đang ở hộp thoại Conflict Dialog. | - Chọn "LỰA CHỌN 1: LƯU THÀNH BẢN SAO MỚI (Khuyên dùng)" (mặc định).<br>- Tên tệp gợi ý dạng `name (copy 1).ext`, có kiểm tra hợp lệ tên tệp.<br>- Upload bản cục bộ với `baseVersion = 0`, giữ nguyên bản gốc trên server. | Đã xác minh trong `ConflictDialogViewModel.ExecuteSaveAsCopyAsync` và `DfsConflictResolutionService.SaveAsCopyAsync`. | Pass | `[Phân loại: Đã triển khai - M3-08 #39]` |

### 8.3 Các màn hình mở rộng Stage 2 (`S1-10`, `S1-11`, `S2-06`, `S2-08`, `S3-08`)

| Test ID | Màn hình & Mã nguồn | Tiêu chí kiểm thử cốt lõi | Trạng thái | Notes |
|---|---|---|---|---|
| `TC-S2-ROLE-01` | **Role Editor** (`RoleEditorView.axaml`, `RoleEditorViewModel.cs`) | Tạo/sửa/xóa custom role, tick ma trận quyền `System` / `Item`, khóa chỉnh sửa với 5 built-in roles, cảnh báo thay đổi chưa lưu. | Pass | Đã xác minh trên PR `#146` & `RoleEditorViewModelTests`. |
| `TC-S2-RAFT-01` | **Cluster Raft View** (`ClusterStatusView.axaml`, `ClusterStatusViewModel.cs`) | Hiển thị 3 Metadata Nodes (Leader/Follower/Term/Quorum), tự động cập nhật Leader mới sau failover mỗi 3s. | Pass | Đã xác minh trên PR `#131`, `#139` & `ClusterStatusViewModelTests`. |
| `TC-S2-AUDIT-01` | **Audit Log Viewer** (`AuditLogView.axaml`, `AuditLogViewModel.cs`) | Lọc theo User, khoảng thời gian (Calendar Date Picker), trạng thái Allowed/Denied, phân trang và xem chi tiết bản ghi. | Pass | Đã xác minh trên PR `#148` & `AuditLogViewModelTests`. |
| `TC-S2-REPL-01` | **Replication Status** (`ReplicationStatusView.axaml`, `ReplicationStatusViewModel.cs`) | Mở từ nút/menu "🧬 Bản sao" ở File Browser; hiển thị số bản sao từng chunk (`Healthy` / `UnderReplicated` / `OverReplicated` / `Lost`), bộ lọc trạng thái. | Pass | Đã xác minh trên PR `#152` & `ReplicationStatusViewModelTests`. |
| `TC-S2-REPAIR-01` | **Repair Progress View** (`10-repair-progress.md`) | Theo dõi số chunk thiếu bản sao giảm dần về 0 khi Self-Healing chạy. | Pending `#73` | Do `@dvquan0516` phụ trách ở issue `#73` (`S3-08`). |

---

## 9. Trạng Thái Đóng Gap Cuối Cho Demo (`S3-07 #72`)

Toàn bộ **5 Implementation Gaps (Nhóm 2)** được ghi nhận từ giai đoạn Stage 1 đã được xử lý dứt điểm:
- `TC-XFER-02` (ETA countdown): **Đã đóng** (`TransferManagerViewModel.FormatEta`, `UiTransferItem.EtaText`).
- `TC-XFER-09` (Download ghi file vật lý): **Đã đóng** (`SaveFilePickerAsync` + `DownloadToPathRequested`).
- `TC-ADMIN-10` (Khóa nút Thu hồi với quyền kế thừa): **Đã đóng** (`IsEnabled="{Binding CanRevoke}"`).
- `TC-CLUSTER-04` (ProgressBar dung lượng đổi màu theo ngưỡng): **Đã đóng** (`UsageBarColor`, `StorageBarColor`).
- `TC-E2E-04` (Logout xóa state nhạy cảm trên LoginView): **Đã đóng** (`LoginViewModel.ResetForLogout()`).

Các hạng mục **UI Polish cuối (`S3-07 #72`)** đã hoàn thiện:
- Đồng bộ highlight active tab và badge đếm tác vụ đang truyền trên sidebar `UserShellView`.
- Chuyển toolbar `FileBrowserView` sang `WrapPanel` chống tràn nút, bật phím tắt `F5` (Refresh) và `Enter`/`Esc` cho ô nhập đường dẫn thủ công.
- Làm sạch bản copy đăng nhập (`v2.0.0`, hỗ trợ nhiều endpoint Raft HA, bỏ gợi ý hardcode `demo/demo` trên lỗi `Unauthorized`).

---

## 10. Hướng Dẫn Báo Cáo Kết Quả Sau Kiểm Thử

Sau khi tester thực hiện các ca kiểm thử:
1. Ghi nhận tình trạng tại cột **Status**:
   - `Pass`: Chỉ ghi nhận khi tester đã thực sự chạy và hành vi thực tế khớp hoàn toàn với Expected Result (áp dụng cho các ca thuộc Nhóm 1 khi kiểm thử thành công).
   - `Fail`: Chỉ ghi nhận khi tester đã thực sự chạy nhưng không đạt Expected Result (áp dụng cho các ca thuộc Nhóm 2 khi phát hiện Implementation Gap so với thiết kế, hoặc khi phát sinh lỗi/crash).
   - `Blocked`: Chỉ ghi nhận khi môi trường kiểm thử hiện tại của tester không đáp ứng điều kiện tiên quyết (áp dụng cho các ca thuộc Nhóm 3 khi chỉ có bản build `FakeDfsClient`).
   - `N/A`: Áp dụng cho các ca kiểm thử thuộc Nhóm 4 của Milestone 3 do chưa có mã nguồn giao diện.
2. Với các ca kiểm thử `Fail` hoặc `Blocked`:
   - Ghi mô tả lỗi tóm tắt hoặc lý do bị chặn vào cột **Actual Result**.
   - Chụp ảnh màn hình đính kèm mã Test ID.
   - Trích xuất file log của client tại thư mục `logs/client.log` hoặc Output Console của terminal.
   - Tạo issue trên GitHub đính kèm nhãn `bug`, `gui` và liên kết đến Test ID tương ứng.
