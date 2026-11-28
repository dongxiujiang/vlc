@echo off
setlocal
cd /d "%~dp0" || goto failed
set "repo_url=https://github.com/dongxiujiang/vlc.git"
where git.exe >nul 2>&1 || goto failed
if not exist ".git" (
    git init -b main || goto failed
)
set "branch="
for /f %%B in ('git symbolic-ref --quiet --short HEAD') do set "branch=%%B"
if not "%branch%"=="main" (
    echo Switch to the main branch before publishing.
    goto failed
)
git rev-parse --verify --quiet HEAD >nul
if errorlevel 1 (
    git diff --cached --quiet
    if errorlevel 1 (
        echo The index already contains staged changes. Review and commit them before publishing.
        goto failed
    )
    git add -- .gitignore AGENTS.md Build-Android.cmd Upload-GitHub.cmd Directory.Build.props NuGet.Config README.md THIRD_PARTY_NOTICES.md VaultMedia.slnx deploy docs licenses samples/README.txt samples/demo.vmedia src tests tools || goto failed
    git commit -m "Import VaultMedia players and Docker download site" || goto failed
)
set "dirty="
for /f "delims=" %%S in ('git status --porcelain') do set "dirty=yes"
if defined dirty (
    echo The worktree has remaining changes. Review and commit them before publishing.
    goto failed
)
echo Pushing the local main branch to %repo_url%
git push "%repo_url%" refs/heads/main:refs/heads/main || goto failed
for /f %%H in ('git rev-parse HEAD') do set "local_head=%%H"
set "remote_head="
for /f "tokens=1" %%H in ('git ls-remote --exit-code "%repo_url%" refs/heads/main') do set "remote_head=%%H"
if /i not "%local_head%"=="%remote_head%" (
    echo Could not confirm that GitHub main matches this commit.
    goto failed
)
echo Published and verified %local_head%
pause
exit /b 0
:failed
echo Upload did not complete. See the Git message above.
pause
exit /b 1
