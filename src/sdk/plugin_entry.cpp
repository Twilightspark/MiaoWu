#include "sdk/plugin_host.h"

#include "protocol/frame_decoder.h"
#include "protocol/frame_encoder.h"

#include <QCoreApplication>
#include <QtEndian>
#include <cstdio>
#include <cstdlib>
#include <thread>
#ifdef Q_OS_WIN
#include <fcntl.h>
#include <io.h>
#endif

namespace mw::sdk {
namespace {
using namespace core;
using namespace protocol;

bool sendControl(const JsonValue &message)
{
    const auto result = FrameEncoder::encode(message, Direction::PluginToKernel);
    const auto *bytes = std::get_if<QByteArray>(&result);
    return bytes && std::fwrite(bytes->constData(), 1, bytes->size(), stdout) == std::size_t(bytes->size())
        && std::fflush(stdout) == 0;
}

void readControl(PluginHost &host)
{
    FrameDecoder decoder(Direction::KernelToPlugin);
    bool rejected = false;
    auto receive = [&](const JsonValue &message) {
        QMetaObject::invokeMethod(&host, [&] {
            if (std::holds_alternative<Error>(host.acceptControl(message))) {
                rejected = true;
                host.controlEof(false);
            }
        }, Qt::BlockingQueuedConnection);
    };
    auto feed = [&](const QByteArray &bytes) {
        if (std::holds_alternative<Error>(decoder.feed(bytes, receive))) {
            QMetaObject::invokeMethod(&host, [&] { host.controlEof(false); }, Qt::BlockingQueuedConnection);
            return false;
        }
        return !rejected;
    };

    for (;;) {
        QByteArray header(frameHeaderBytes, '\0');
        header.truncate(int(std::fread(header.data(), 1, header.size(), stdin)));
        if (!feed(header))
            return;
        if (header.size() != frameHeaderBytes)
            break;

        // 长度前缀已由解码器验证。阻塞读取限制在独立线程和单帧范围。
        int remaining = int(qFromBigEndian<quint32>(header.constData()));
        while (remaining) {
            QByteArray bytes(qMin(remaining, 16384), '\0');
            bytes.truncate(int(std::fread(bytes.data(), 1, bytes.size(), stdin)));
            if (!feed(bytes))
                return;
            if (bytes.isEmpty())
                break;
            remaining -= bytes.size();
        }
        if (remaining)
            break;
    }
    const bool clean = !std::ferror(stdin) && std::holds_alternative<std::monostate>(decoder.finish());
    QMetaObject::invokeMethod(&host, [&, clean] { host.controlEof(clean); }, Qt::BlockingQueuedConnection);
}
} // namespace

int runPlugin(Plugin &plugin, Limits limits)
{
#ifdef Q_OS_WIN
    if (_setmode(_fileno(stdin), _O_BINARY) < 0 || _setmode(_fileno(stdout), _O_BINARY) < 0)
        return 2;
#endif
    if (!QCoreApplication::instance())
        return 2;
    PluginHost host(plugin, std::move(limits), sendControl, [](int code) { QCoreApplication::exit(code); });
    std::thread([&host] { readControl(host); }).detach();
    const int result = QCoreApplication::exec();
    if (host.state() != PluginHost::State::Stopped)
        host.controlEof();
    // 生命周期回调与资源已清理，退出进程以结束可能仍阻塞在 stdin 的线程。
    std::_Exit(result);
}
} // namespace mw::sdk
