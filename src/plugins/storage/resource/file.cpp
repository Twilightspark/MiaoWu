#include "file.h"

namespace mw::resource {
std::optional<File> checkedFile(const QString &root,const QString &relative)
{
    return mw::platform::checkedFile(root,relative);
}
}
