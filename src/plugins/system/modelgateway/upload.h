#pragma once

#include <QIODevice>
#include <algorithm>
#include <cstring>

namespace mw::model {
// A buffered upload lets Qt retry a POST after the peer closes without headers.
class Upload final : public QIODevice {
public:
    explicit Upload(QByteArray bytes) : bytes_(std::move(bytes)) { open(QIODevice::ReadOnly); }
    bool isSequential() const override { return true; }
    bool reset() override { return false; }
    qint64 bytesAvailable() const override { return bytes_.size() - offset_ + QIODevice::bytesAvailable(); }

protected:
    qint64 readData(char *target,qint64 limit) override
    {
        const auto count = std::min(limit, qint64(bytes_.size()) - offset_);
        if (count > 0) {
            std::memcpy(target,bytes_.constData()+offset_,size_t(count));
            offset_ += count;
        }
        return count;
    }
    qint64 writeData(const char *,qint64) override { return -1; }

private:
    QByteArray bytes_;
    qint64 offset_ = 0;
};
} // namespace mw::model
