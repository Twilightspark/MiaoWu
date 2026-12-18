#include "workbench_font.h"

#include <QApplication>
#include <QFontDatabase>

static void initializeWorkbenchFonts()
{
    Q_INIT_RESOURCE(workbench_fonts);
}

namespace mw::workbench {

bool applyWorkbenchFont()
{
    initializeWorkbenchFonts();
    const int regular = QFontDatabase::addApplicationFont(QStringLiteral(":/workbench/fonts/MiSans-Regular.ttf"));
    if (regular < 0)
        return false;
    const auto families = QFontDatabase::applicationFontFamilies(regular);
    if (families.isEmpty())
        return false;

    const auto family = families.first();
    const int bold = QFontDatabase::addApplicationFont(QStringLiteral(":/workbench/fonts/MiSans-Bold.ttf"));
    auto font = QApplication::font();
    font.setFamily(family);
    QApplication::setFont(font);

    return bold >= 0 && QFontDatabase::applicationFontFamilies(bold).contains(family);
}

}
