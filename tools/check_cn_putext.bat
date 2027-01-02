@echo off
rem 提交前跑一次：确认没有 Cv2.PutText 在画中文（OpenCV 画不了中文，会变成问号）
rem 用法：tools\check_cn_putext.bat            正常检查，有问题返回非 0
rem       tools\check_cn_putext.bat --list-ok  连"确认安全"的调用也列出来
python "%~dp0check_cn_putext.py" %*
exit /b %ERRORLEVEL%
