#include "launcher.h"

#include <QCoreApplication>

int main(int argc, char *argv[])
{
    QCoreApplication app(argc, argv);
    return mw::app::Launcher{}.run(app.arguments().mid(1));
}
