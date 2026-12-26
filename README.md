# UniDrive

Mount multiple Google Drive and OneDrive accounts as a single drive letter in Windows File Explorer.

- WinFsp virtual drive, one folder per account
- SQLite metadata index for instant listings
- On-demand streaming downloads with a local block cache
- Two-way background sync, deletes go to cloud trash
- Optional AES-256 encrypted folders
- Tokens protected with Windows DPAPI, no backend server

## Status
Step 1: single Google account, read-only — done
Step 2: tray app with Add account (next)

## Requirements
- Windows 10/11, .NET 8 SDK
- WinFsp (https://winfsp.dev) with the "Developer" feature installed
