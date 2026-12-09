@echo off
set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
%CSC% -nologo -target:winexe -optimize+ -platform:anycpu -win32icon:icon.ico -out:bbwebInstaller.exe -r:System.dll -r:System.Core.dll -r:System.Drawing.dll -r:System.Windows.Forms.dll -r:System.Runtime.Serialization.dll -r:System.Xml.dll Program.cs
