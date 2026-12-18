#pragma once
#include "platform/checked_project_file.h"

namespace mw::resource {
using mw::platform::File;
std::optional<File> checkedFile(const QString &root,const QString &relative);
}
