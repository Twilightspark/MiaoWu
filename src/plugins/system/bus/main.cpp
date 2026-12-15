#include "plugins/system/bus/bus_host.h"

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

namespace {
void readControl(mw::bus::BusHost &host)
{
    using namespace mw::core;
    using namespace mw::protocol;
    FrameDecoder decoder(Direction::KernelToBus);
    bool rejected = false;
    auto send = [&host, &rejected](const JsonValue &value) {
        // 同步交付以限制读取线程与事件循环之间的积压。
        QMetaObject::invokeMethod(&host, [&] {
            if (!host.control(value)) {
                rejected = true;
                std::fputs("MW/2 bus rejected control state or payload\n", stderr);
                QCoreApplication::exit(2);
            }
        }, Qt::BlockingQueuedConnection);
    };
    auto feed = [&](const QByteArray &bytes) {
        if (std::holds_alternative<Error>(decoder.feed(bytes, send))) {
            std::fputs("Invalid MW/2 bus control frame\n", stderr);
            QMetaObject::invokeMethod(&host, [] { QCoreApplication::exit(2); }, Qt::BlockingQueuedConnection);
            return false;
        }
        return !rejected;
    };

    for (;;) {
        QByteArray header(frameHeaderBytes, '\0');
        const auto count = std::fread(header.data(), 1, header.size(), stdin);
        header.truncate(int(count));
        if (!feed(header))
            return;
        if (header.size() != frameHeaderBytes)
            break;

        int remaining = int(qFromBigEndian<quint32>(header.constData()));
        while (remaining) {
            QByteArray bytes(qMin(remaining, 16384), '\0');
            const auto read = std::fread(bytes.data(), 1, bytes.size(), stdin);
            bytes.truncate(int(read));
            if (!feed(bytes))
                return;
            if (bytes.isEmpty())
                break;
            remaining -= bytes.size();
        }
        if (remaining)
            break;
    }
    const bool clean = std::holds_alternative<std::monostate>(decoder.finish());
    if (!clean)
        std::fputs("Truncated MW/2 bus control frame\n", stderr);
    QMetaObject::invokeMethod(&host, [clean] { QCoreApplication::exit(clean ? 0 : 2); }, Qt::BlockingQueuedConnection);
}
} // namespace

int main(int argc, char **argv)
{
#ifdef Q_OS_WIN
    _setmode(_fileno(stdin), _O_BINARY);
    _setmode(_fileno(stdout), _O_BINARY);
#endif
    QCoreApplication app(argc, argv);
    mw::core::SteadyClock clock;
    mw::bus::BusHost host(clock);
    std::thread([&] { readControl(host); }).detach();
    // 关闭监听器之前，最后一条 ACK 已同步写出。线程可能仍阻塞于私有 stdin。
    const int result = app.exec();
    host.closeListener();
    std::_Exit(result);
}
