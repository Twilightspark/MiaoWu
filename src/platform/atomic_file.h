#pragma once
#include "core/error.h"

#include <QByteArray>
#include <functional>

namespace mw::platform {
enum class AtomicPoint { Written, Flushed, Replaced };
using AtomicObserver = std::function<void(AtomicPoint)>;

// 目标与临时文件位于同一目录。返回错误后调用方须重新读取目标判断提交状态。
core::Result<void> replaceFile(const QString &target,const QByteArray &data,AtomicObserver observer = {});
}
