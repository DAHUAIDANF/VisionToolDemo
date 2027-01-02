@echo off
rem 提交前跑一次：确认没有"Mat 分配了没人释放"、"反复 new 的窗口注册了主题却不注销"、
rem               "静态集合只增不删"这三类内存风险
rem 用法：tools\check_memory_leaks.bat                正常检查，有问题返回非 0
rem       tools\check_memory_leaks.bat --update-baseline  人工确认后写入基线（要补理由）
python "%~dp0check_memory_leaks.py" %*
exit /b %ERRORLEVEL%
