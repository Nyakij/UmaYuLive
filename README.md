# UmaYuLive — Add-on & Patch Kit for UmaYu (3D Live & Race 3D)

[English](#english) · [Tiếng Việt](#tiếng-việt)

---

## English

An **Add-on & automated patch kit** for [UmaYu](https://github.com/Nyakij/UmaYu) that lets you build the **Live 3D** and **Race 3D** companion player (`UmaYuLive.exe`) directly on your PC from [katboi01/UmaViewer](https://github.com/katboi01/UmaViewer), complete with camera angle fixes, Live 3D stage object/lighting fixes, IPC bridge, and Race 3D support.

### Requirements & Compatible `UmaViewer` Version

| Component | Required Version |
|---|---|
| **Upstream `katboi01/UmaViewer`** | Commit [`07f82e9fa08f23c1cda3a9be3045a09372eae8bb`](https://github.com/katboi01/UmaViewer/commit/07f82e9fa08f23c1cda3a9be3045a09372eae8bb) (`2026-07-18`) |
| **Unity Editor** | `2022.3.62f3` (recommended) or `2022.3.62f1` with **Windows Build Support (IL2CPP)** |
| **Visual Studio Build Tools** | Visual Studio 2022 with **Desktop development with C++** (MSVC v143 + Windows SDK) |
| **OS** | Windows 10 / 11 (64-bit) |

> [!WARNING]
> **Only compatible with `UmaViewer` commit `07f82e9f` (`2026-07-18`).**
> Newer `UmaViewer` versions will fail to patch. Let the setup script download the exact commit automatically.

### Quick Setup & Build

#### Option 1: Double-click Menu (Recommended)
1. Double-click **`Setup-UmaYuLive.bat`**.
2. Choose **`[2]`** to automatically download `UmaViewer @ 07f82e9f`, clean duplicate legacy files, apply all 64 patches (SHA-256 verified), copy all add-on files, and build `work\UmaYuLiveBuild\UmaYuLive.exe`.

#### Option 2: PowerShell CLI
```powershell
# Auto-download UmaViewer @ 07f82e9f, apply patches & add-on (project only, no Unity build yet)
powershell -ExecutionPolicy Bypass -File .\setup-umayu-live.ps1

# Auto-download + patch + build a clean UmaYuLive.exe (strips PDB / DoNotShip folders)
powershell -ExecutionPolicy Bypass -File .\setup-umayu-live.ps1 -Build -CleanBuild

# Use an existing local UmaViewer folder at commit 07f82e9f
powershell -ExecutionPolicy Bypass -File .\setup-umayu-live.ps1 -SourceDir "C:\Path\To\UmaViewer-07f82e9f" -Build -CleanBuild

# Dry-run SHA-256 check on an existing UmaViewer folder (modifies nothing)
powershell -ExecutionPolicy Bypass -File .\setup-umayu-live.ps1 -SourceDir "C:\Path\To\UmaViewer" -DryRun

# Rebuild into the same folder while keeping Unity's Library\ import cache
powershell -ExecutionPolicy Bypass -File .\setup-umayu-live.ps1 -PreserveLibrary

# Check the build toolchain only (Unity Editor, IL2CPP module, VS C++ tools, output lock)
powershell -ExecutionPolicy Bypass -File .\setup-umayu-live.ps1 -CheckEnvironment
```

### Rebuilds, Toolchain Checks & Safety Guards

- Unity Hub editors are discovered from `editors-v2.json` and `secondaryInstallPath.json` as well as the standard Hub folders, so custom editor install locations work.
- `-Build` verifies the **Windows IL2CPP** module, the **Visual Studio 2022 C++** toolset (through `vswhere.exe`) and that `UmaYuLive.exe` in the build folder is not running before Unity is launched.
- `-PreserveLibrary` keeps an existing `Library\` import cache, so a rebuild re-imports only the assets that changed.
- The ZIP fallback downloads to a `.part` file and only renames it after a complete transfer; archives are extracted with Zip-Slip protection (absolute paths, `..`, drive prefixes and symlinks are rejected).
- If Windows Defender or another antivirus product quarantines upstream `CySpringPlugin.dll`, the script reports it explicitly instead of failing with a bare error.
- Menu entry **`[5]`** in `Setup-UmaYuLive.bat` runs the same toolchain check without patching anything.

### Linking `UmaYuLive.exe` to UmaYu

1. Open **UmaYu** → **Settings (⚙)** → **Game audio**.
2. Enable **Unity Live (3D)** and select `work\UmaYuLiveBuild\UmaYuLive.exe`.
3. Set your local game data folder (`Persistent`) on the same page, then open the **Live** tab (`Ctrl+6`) or **Race sim (3D)**.

### Repository Structure

- `addon/` — Custom C# scripts, shaders, OFL fonts, and icon (81 files + `.meta`).
- `patches/manifest.json` — Pinned upstream commit (`07f82e9f`) and SHA-256 verification table.
- `patches/delete_files.json` — Legacy/duplicate files from commit `07f82e9f` removed before building.
- `patches/files/*.upatch.json` — 64 zero-context patches (camera, Live 3D objects, lighting, CySpring, Race DB, URP).
- `setup-umayu-live.ps1` / `Setup-UmaYuLive.bat` — Automated installer, patcher, and Unity batch builder.

---

## Tiếng Việt

Bộ **Add-on + Script áp patch tự động** dành cho [UmaYu](https://github.com/Nyakij/UmaYu), giúp bạn tự dựng bản phát **Live 3D** và **Race 3D** (`UmaYuLive.exe`) trực tiếp trên máy từ [katboi01/UmaViewer](https://github.com/katboi01/UmaViewer), kèm đầy đủ các bản sửa lỗi góc camera, vật thể sân khấu Live 3D, ánh sáng/hiệu ứng, giao thức IPC và chế độ Race 3D.

### Yêu cầu & Phiên bản `UmaViewer` tương thích

| Thành phần | Phiên bản yêu cầu |
|---|---|
| **Upstream `katboi01/UmaViewer`** | Commit [`07f82e9fa08f23c1cda3a9be3045a09372eae8bb`](https://github.com/katboi01/UmaViewer/commit/07f82e9fa08f23c1cda3a9be3045a09372eae8bb) (`2026-07-18`) |
| **Unity Editor** | `2022.3.62f3` (khuyến nghị) hoặc `2022.3.62f1` kèm **Windows Build Support (IL2CPP)** |
| **Visual Studio Build Tools** | Visual Studio 2022 kèm **Desktop development with C++** (MSVC v143 + Windows SDK) |
| **Hệ điều hành** | Windows 10 / 11 (64-bit) |

> [!WARNING]
> **Chỉ tương thích với `UmaViewer` commit `07f82e9f` (`2026-07-18`).**
> Các phiên bản `UmaViewer` mới hơn sẽ bị lỗi khi áp patch. Hãy để script tự động tải đúng phiên bản này.

### Hướng dẫn cài đặt & Build nhanh

#### Cách 1: Dùng menu bấm đúp (Khuyến nghị)
1. Bấm đúp tệp **`Setup-UmaYuLive.bat`**.
2. Chọn **`[2]`** để script tự tải `UmaViewer @ 07f82e9f`, xóa các file trùng lặp cũ, áp toàn bộ 64 bản vá (kiểm tra SHA-256), cài add-on và tự động build ra `work\UmaYuLiveBuild\UmaYuLive.exe`.

#### Cách 2: Chạy bằng PowerShell
```powershell
# Tự tải UmaViewer @ 07f82e9f, áp patch và cài add-on (chưa build Unity)
powershell -ExecutionPolicy Bypass -File .\setup-umayu-live.ps1

# Tự tải + áp patch + tự động build UmaYuLive.exe sạch (xóa PDB / DoNotShip)
powershell -ExecutionPolicy Bypass -File .\setup-umayu-live.ps1 -Build -CleanBuild

# Nếu bạn đã có sẵn thư mục UmaViewer ở đúng commit 07f82e9f
powershell -ExecutionPolicy Bypass -File .\setup-umayu-live.ps1 -SourceDir "C:\Path\To\UmaViewer-07f82e9f" -Build -CleanBuild

# Chỉ kiểm tra SHA-256 của thư mục UmaViewer sẵn có (không sửa file nào)
powershell -ExecutionPolicy Bypass -File .\setup-umayu-live.ps1 -SourceDir "C:\Path\To\UmaViewer" -DryRun

# Build lại vào đúng thư mục cũ và giữ cache import Library\ của Unity
powershell -ExecutionPolicy Bypass -File .\setup-umayu-live.ps1 -PreserveLibrary

# Chỉ kiểm tra bộ công cụ build (Unity Editor, IL2CPP, VS C++, khóa file output)
powershell -ExecutionPolicy Bypass -File .\setup-umayu-live.ps1 -CheckEnvironment
```

### Build lại, kiểm tra bộ công cụ & các lớp bảo vệ

- Script tìm Unity Editor qua `editors-v2.json` và `secondaryInstallPath.json` của Unity Hub, bên cạnh các thư mục Hub mặc định — nên vẫn nhận ra editor cài ở vị trí tùy chỉnh.
- `-Build` kiểm tra module **Windows IL2CPP**, bộ C++ của **Visual Studio 2022** (qua `vswhere.exe`) và việc `UmaYuLive.exe` trong thư mục build có đang chạy hay không trước khi gọi Unity.
- `-PreserveLibrary` giữ cache import `Library\` sẵn có, nên lần build lại chỉ import những asset đã thay đổi.
- Nhánh tải ZIP dự phòng ghi ra file `.part` rồi chỉ đổi tên khi tải xong; khi giải nén có chặn Zip-Slip (từ chối đường dẫn tuyệt đối, `..`, tiền tố ổ đĩa và symlink).
- Nếu Windows Defender hoặc phần mềm diệt virus khác cách ly `CySpringPlugin.dll` của upstream, script báo rõ nguyên nhân thay vì lỗi chung chung.
- Mục **`[5]`** trong `Setup-UmaYuLive.bat` chạy đúng bước kiểm tra bộ công cụ này mà không sửa gì.

### Liên kết `UmaYuLive.exe` với UmaYu

1. Mở **UmaYu** → **Cài đặt (⚙)** → **Âm thanh game (Game audio)**.
2. Bật chế độ **Unity Live (3D)** và chọn tệp `work\UmaYuLiveBuild\UmaYuLive.exe` vừa build.
3. Cấu hình đường dẫn dữ liệu game (`Persistent`) tại cùng trang Cài đặt rồi mở tab **Live** (`Ctrl+6`) hoặc **Race sim (3D)** để sử dụng.

### Cấu trúc thư mục

- `addon/` — Các file C#, shader, font OFL và icon bổ sung (81 file + `.meta`).
- `patches/manifest.json` — Thông tin commit upstream được khóa (`07f82e9f`) và bảng mã băm kiểm chứng SHA-256.
- `patches/delete_files.json` — Danh sách các file trùng lặp/cũ từ commit `07f82e9f` cần xóa trước khi build.
- `patches/files/*.upatch.json` — 64 bản vá zero-context sửa lỗi góc camera, vật thể Live 3D, ánh sáng, CySpring, Race DB và URP.
- `setup-umayu-live.ps1` / `Setup-UmaYuLive.bat` — Bộ cài đặt, áp patch và build tự động.
