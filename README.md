# Trae 自动签到 Helper

多账号 · 本地运行 · 只读取本机登录态。用于自动完成 Trae CN 的每日积分签到。

## 功能

- 多账号签到：读取本机 Trae CN 登录态，或用独立档案登录并收录其它账号
- 每日定时自动签到（Windows 计划任务）
- 令牌自动续期：独立档案收录的账号在令牌进入续期窗口时，自动拉起该档案的 Trae CN 完成续期
- 本地网页控制台：`http://127.0.0.1:47823`

## 编译

需要 .NET Framework 4.x 自带的 `csc.exe`：

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

产物 `TraeCheckinHelper.exe` 与源码同目录。

## 使用

1. 启动：双击 `start-helper.vbs`（或运行 `start-helper.ps1`）。已在运行则只打开网页界面。
2. 添加账户：网页点击「添加账户」，会拉起一个独立档案的 Trae 登录窗口，登录完成后自动收录。
   也可把其它机器的 `storage.json` 放进 `%LOCALAPPDATA%\TraeCheckinHelper\imports`，重启工具后批量导入。
3. 每日自动签到：在网页里设置时间并保存，工具会创建计划任务 `TraeCheckinHelper_Daily`。
4. 静默签到：`TraeCheckinHelper.exe --silent-checkin`（供计划任务调用）。

数据目录：`%LOCALAPPDATA%\TraeCheckinHelper`

| 路径 | 说明 |
| --- | --- |
| `accounts.json` | 账号与令牌（Windows DPAPI 当前用户加密） |
| `profiles\` | 独立登录档案（每个账号一份） |
| `imports\` | 批量导入的登录态文件 |
| `helper.log` | 运行日志 |

## 令牌自动续期

Trae CN 的 access token 有效期约 14 天，refresh token 约 6 个月。工具在签到前判断：

- 剩余不足 1 天，或剩余不足生命周期的三分之一时，自动拉起该账号的独立档案 Trae CN，由官方客户端完成续期；检测到新令牌后更新存档并关闭进程（窗口自动最小化）。
- 令牌已过期时不会自动拉起（避免客户端清空会话），需要用「添加账户」重新登录。
- 主安装账号（当前正在使用的账号）不自动拉起，保持 Trae CN 正常运行即可自行续期。

## 说明与风险

- 工具只在本机读取 Trae CN 的登录态，令牌用 DPAPI 加密保存，不上传任何服务器。
- 请不要把 `%LOCALAPPDATA%\TraeCheckinHelper` 目录或 `accounts.json` 分享给他人。
- 源码包含登录态解密常量与接口地址，仅供个人学习与自用；使用产生的账号风险由使用者自行承担。
