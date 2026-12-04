using System.Runtime.CompilerServices;

// 传输层的回环隧道与 Happy Eyeballs 是内部实现，测试需要直接覆盖地址排序、
// CONNECT 解析与字节对拷，因此只对测试程序集开放。
[assembly: InternalsVisibleTo("MiaoWu.Tests")]
