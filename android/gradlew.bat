@echo off
@chcp 65001 >nul
rem Gradle 启动入口；优先复用项目内工具，否则使用官方 Wrapper JAR。
setlocal
rem 项目路径直接取脚本目录，支持中文目录名。
set "ASM_PROJECT=%~dp0"
if exist "%ASM_PROJECT%.tools\gradle-8.11.1\bin\gradle.bat" goto local_gradle
rem Java 可执行文件优先来自用户配置的 JAVA_HOME。
set "ASM_JAVA=java.exe"
if defined JAVA_HOME set "ASM_JAVA=%JAVA_HOME%\bin\java.exe"
"%ASM_JAVA%" -Dfile.encoding=UTF-8 -Djdk.net.unixdomain.tmpdir=__aisession_tcp__ %JAVA_OPTS% %GRADLE_OPTS% -classpath "%ASM_PROJECT%gradle\wrapper\gradle-wrapper.jar" org.gradle.wrapper.GradleWrapperMain %*
exit /b %ERRORLEVEL%

:local_gradle
rem 独立标签确保原样返回 Gradle 失败状态，避免括号内提前展开错误码。
call "%ASM_PROJECT%.tools\gradle-8.11.1\bin\gradle.bat" %*
exit /b %ERRORLEVEL%
