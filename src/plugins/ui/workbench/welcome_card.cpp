#include "welcome_card.h"
#include "shell_chrome.h"
#include "welcome_setup.h"
#include <QDateTime>
#include <QPointer>

#include <QComboBox>
#include <QCheckBox>
#include <QDir>
#include <QEvent>
#include <QFileDialog>
#include <QHBoxLayout>
#include <QLabel>
#include <QLineEdit>
#include <QListView>
#include <QPainter>
#include <QScrollArea>
#include <QStyle>
#include <QSignalBlocker>
#include <QStandardItemModel>
#include <QStyledItemDelegate>

#include <algorithm>
#include <cmath>
#include <utility>

namespace mw::workbench {
namespace {
QString copy(const char *text) { return QString::fromUtf8(text); }

enum class Action { Folder, Eye, Enter };

class CardBody final : public QWidget {
public:
    void setDivider(QRect bounds)
    {
        divider_ = bounds;
        update();
    }
protected:
    void paintEvent(QPaintEvent *) override
    {
        QPainter painter(this);
        painter.fillRect(divider_, QColor("#c6d9dc"));
    }
private:
    QRect divider_;
};

class CardButton final : public QToolButton {
public:
    CardButton(QWidget *parent, const char *name, QString label, Action action)
        : QToolButton(parent), action_(action)
    {
        setObjectName(QString::fromLatin1(name));
        setAccessibleName(label);
        setToolTip(label);
        setFocusPolicy(Qt::StrongFocus);
        setCursor(Qt::PointingHandCursor);
        if (action == Action::Enter)
            setText(label);
        else {
            setFixedWidth(44);
            setMinimumHeight(44);
        }
        motion_.setDuration(360);
        motion_.setStartValue(0.);
        motion_.setEndValue(1.);
        connect(&motion_, &QVariantAnimation::valueChanged, this, [this] { update(); });
        connect(this, &QToolButton::clicked, this, [this] {
            if (action_ == Action::Eye && shellMotionEnabled(*window())) {
                motion_.stop();
                motion_.start();
            }
        });
    }

protected:
    void paintEvent(QPaintEvent *) override
    {
        QPainter p(this);
        p.setRenderHint(QPainter::Antialiasing);
        const bool primary = action_ == Action::Enter;
        const bool hover = underMouse() || hasFocus();
        const QRectF bounds = QRectF(rect()).adjusted(1, 1, -1, -1);
        if (primary) {
            QLinearGradient fill(bounds.topLeft(), bounds.bottomRight());
            fill.setColorAt(0, hover ? QColor("#bbf4e4") : QColor("#b4ecdc"));
            fill.setColorAt(1, isDown() ? QColor("#79c9c7") : QColor("#8edbd9"));
            const auto outline = continuousOutline(bounds, 16);
            p.fillPath(outline, fill);
            p.setPen(QPen(QColor("#8fcac1"), 1));
            p.drawPath(outline);
            p.setPen(QColor("#0a4944"));
            QFont title = font();
            title.setPixelSize(15);
            title.setBold(true);
            p.setFont(title);
            p.drawText(bounds, Qt::AlignCenter, text());
        }
        const QPointF center(primary ? width() - 26 : width() / 2., height() / 2.);
        const qreal radius = isDown() ? 14.5 : 16;
        const QRectF surface(center.x() - radius, center.y() - radius, 2 * radius, 2 * radius);
        QLinearGradient tint(surface.topLeft(), surface.bottomRight());
        tint.setColorAt(0, QColor("#f2fffb"));
        tint.setColorAt(1, hover || isChecked() ? QColor("#8de2d1") : QColor("#c5eee6"));
        p.setBrush(tint);
        p.setPen(QPen(QColor(255, 255, 255, 225), 1));
        p.drawEllipse(surface);
        p.translate(center);
        p.setBrush(Qt::NoBrush);
        p.setPen(QPen(QColor("#116952"), 1.45, Qt::SolidLine, Qt::RoundCap, Qt::RoundJoin));
        if (primary) {
            if (hover && !isDown() && shellMotionEnabled(*window()))
                p.translate(2, 0);
            p.drawLine(QPointF(-5.5, 0), QPointF(5.5, 0));
            p.drawPolyline(QPolygonF({{1.5, -4}, {5.5, 0}, {1.5, 4}}));
        } else if (action_ == Action::Folder) {
            QPainterPath outline;
            outline.moveTo(-7, 4.5);
            outline.lineTo(-7, -5);
            outline.quadTo(-7, -7, -5, -7);
            outline.lineTo(-2.2, -7);
            outline.lineTo(0, -5);
            outline.lineTo(5, -5);
            outline.quadTo(6.5, -5, 6.5, -3);
            p.drawPath(outline);
            const qreal rise = hover && shellMotionEnabled(*window()) ? 1.8 : 0.;
            p.setBrush(QColor("#b3eadf"));
            p.drawPolygon(QPolygonF({{-7, 4.5}, {-4.8, -2.2 + rise}, {8, -2.2 + rise}, {5.8, 4.5}}));
        } else {
            const bool blinking = motion_.state() == QAbstractAnimation::Running;
            const qreal blink = blinking ? std::pow(std::sin(motion_.currentValue().toReal() * 3.14159), 2) : 0.;
            p.save();
            p.scale(1, 1 - .92 * blink);
            QPainterPath lid;
            lid.moveTo(-7.5, 0);
            lid.cubicTo(-3, -6, 3, -6, 7.5, 0);
            lid.cubicTo(3, 6, -3, 6, -7.5, 0);
            p.drawPath(lid);
            p.setBrush(QColor("#116952"));
            p.drawEllipse(QPointF(hover && !blinking ? -1.5 : 0., 0.), 1.7, 1.7);
            p.restore();
            if (!isChecked() && blink < .4)
                p.drawLine(QPointF(-6, -6), QPointF(6, 6));
        }
    }

    bool event(QEvent *event) override
    {
        if (event->type() == QEvent::Enter || event->type() == QEvent::Leave)
            update();
        return QToolButton::event(event);
    }

private:
    Action action_;
    QVariantAnimation motion_{this};
};

class ProviderCombo final : public QComboBox {
public:
    explicit ProviderCombo(QWidget *parent) : QComboBox(parent) {}

protected:
    void paintEvent(QPaintEvent *event) override
    {
        QComboBox::paintEvent(event);
        QPainter p(this);
        p.setRenderHint(QPainter::Antialiasing);
        p.setPen(QPen(QColor("#566e78"), 1.4, Qt::SolidLine, Qt::RoundCap, Qt::RoundJoin));
        const QPointF center(width() - 12, height() / 2.);
        const qreal sign = view()->isVisible() ? -1 : 1;
        p.drawPolyline(QPolygonF({center + QPointF(-3.5, -sign * 1.5),
                                  center + QPointF(0, sign * 2),
                                  center + QPointF(3.5, -sign * 1.5)}));
    }
};

class ProviderItem final : public QStyledItemDelegate {
public:
    ProviderItem(QComboBox *combo) : QStyledItemDelegate(combo), combo_(combo) {}
    QSize sizeHint(const QStyleOptionViewItem &option, const QModelIndex &index) const override
    {
        return {QStyledItemDelegate::sizeHint(option, index).width() + 44, 44};
    }
    void paint(QPainter *p, const QStyleOptionViewItem &option, const QModelIndex &index) const override
    {
        p->save();
        const bool chosen = index.row() == combo_->currentIndex();
        if (option.state.testFlag(QStyle::State_Selected)) {
            p->setRenderHint(QPainter::Antialiasing);
            p->fillPath(continuousOutline(option.rect.adjusted(4, 1, -4, -1), 10), QColor("#dff4ed"));
        }
        auto font = option.font;
        font.setBold(chosen);
        p->setFont(font);
        p->setPen(QColor(chosen ? "#116952" : "#1d333b"));
        p->drawText(option.rect.adjusted(16, 0, -32, 0), Qt::AlignVCenter | Qt::AlignLeft,
                    index.data().toString());
        if (chosen) {
            p->setRenderHint(QPainter::Antialiasing);
            p->setPen(QPen(QColor("#116952"), 1.7, Qt::SolidLine, Qt::RoundCap, Qt::RoundJoin));
            const QPointF center(option.rect.right() - 17, option.rect.center().y());
            p->drawPolyline(QPolygonF({center + QPointF(-4, 0), center + QPointF(-1, 3),
                                       center + QPointF(5, -3)}));
        }
        p->restore();
    }
private:
    const QComboBox *combo_;
};
}

WelcomeCard::WelcomeCard(QWidget *parent, const WelcomeSetup &setup, std::function<void()> finished, bool editing)
    : QWidget(parent), setup_(setup), finished_(std::move(finished)), scroll_(new QScrollArea(this)),
      body_(new CardBody), form_(new QWidget(body_)), mascot_(new QLabel(body_)),
      optional_(new QLabel(copy(u8"可选"), form_)),
      error_(new QLabel(form_)), keyHint_(new QLabel(form_)), workspace_(new QLineEdit(form_)),
      provider_(new ProviderCombo(form_)), key_(new QLineEdit(form_)),
      folder_(new CardButton(form_, "chooseFolder", copy(u8"更改工作空间 · 选择空文件夹"), Action::Folder)),
      eye_(new CardButton(form_, "showKey", copy(u8"显示密钥"), Action::Eye)),
      enter_(new CardButton(form_, "enterWorkbench", copy(u8"进入工作台"), Action::Enter)),
      keyArea_(new QWidget(form_)), modelArea_(new QWidget(form_)), models_(new QComboBox(modelArea_)),
      network_(new QCheckBox(copy(u8"允许联网获取模型"), form_)), refresh_(new QToolButton(modelArea_)),
      editing_(editing), selectedWorkspace_(editing ? setup.savedWorkspace() : setup.defaultWorkspace())
{
    setObjectName("welcomeCard");
    setAccessibleName(copy(u8"喵悟首次设置"));
    scroll_->setObjectName("welcomeScroll");
    scroll_->setFrameShape(QFrame::NoFrame);
    scroll_->setFocusPolicy(Qt::NoFocus);
    scroll_->setHorizontalScrollBarPolicy(Qt::ScrollBarAlwaysOff);
    scroll_->setWidget(body_);
    scroll_->viewport()->setAutoFillBackground(false);
    body_->setAutoFillBackground(false);
    form_->setObjectName("welcomeForm");
    setStyleSheet(QStringLiteral(
        "QScrollArea#welcomeScroll {background:transparent}"
        "QLabel {color:#1d333b;font-size:14px}"
        "QLabel#workspaceLabel,QLabel#providerLabel {font-weight:700}"
        "QLabel#optional,QLabel#keyHint {color:#566e78;font-size:12px}"
        "QLabel#setupError {color:#a33727;font-size:12px}"
        "QWidget#welcomeField {background:#f4f9fa;border:1px solid #dfebec;border-radius:12px}"
        "QLineEdit,QComboBox {color:#1d333b;background:transparent;border:1px solid transparent;padding:0 4px;font-size:14px}"
        "QLineEdit:focus,QComboBox:focus {background:#e3f5f2;border-radius:8px}"
        "QComboBox::drop-down {border:0;width:24px}"
        "QComboBox::down-arrow {image:none}"
        "QComboBox QAbstractItemView {background:#f5fbfb;color:#1d333b;border:1px solid #c9e4df;outline:0}"
    ));
    const QPixmap source(":/brand/pet.png");
    mascot_->setPixmap(source.copy(408, 175, 464, 464).transformed(QTransform().scale(-1, 1)));
    mascot_->setScaledContents(true);
    mascot_->setAccessibleName(copy(u8"迪迪"));
    optional_->setObjectName("optional");
    error_->setObjectName("setupError");
    error_->setWordWrap(true);
    keyHint_->setObjectName("keyHint");
    workspace_->setObjectName("workspace");
    workspace_->setAccessibleName(copy(u8"工作空间"));
    workspace_->setReadOnly(true);
    folder_->setEnabled(!editing_);
    provider_->setObjectName("providers");
    provider_->setAccessibleName(copy(u8"模型提供商"));
    provider_->setCursor(Qt::PointingHandCursor);
    provider_->setSizeAdjustPolicy(QComboBox::AdjustToMinimumContentsLengthWithIcon);
    provider_->setMinimumContentsLength(0);
    provider_->setView(new QListView);
    provider_->setItemDelegate(new ProviderItem(provider_));
    provider_->setMaxVisibleItems(7);
    for (const auto &entry : welcomeProviders())
        provider_->addItem(entry.name, entry.id);
    if (editing_) {
        const auto index = provider_->findData(setup.savedProvider());
        if (index >= 0)
            provider_->setCurrentIndex(index);
    }
    network_->setObjectName("allowModelNetwork");
    models_->setObjectName("providerModels");
    models_->setEditable(true);
    models_->setInsertPolicy(QComboBox::NoInsert);
    models_->setAccessibleName(copy(u8"模型 ID"));
    models_->lineEdit()->setPlaceholderText(copy(u8"选择或输入模型 ID"));
    models_->lineEdit()->setMaxLength(128);
    refresh_->setObjectName("refreshProviderModels");
    refresh_->setText(copy(u8"刷新"));
    auto *modelLayout = new QHBoxLayout(modelArea_);
    modelLayout->setContentsMargins(0, 0, 0, 0);
    modelLayout->addWidget(models_, 1);
    modelLayout->addWidget(refresh_);
    key_->setObjectName("apiKey");
    key_->setAccessibleName("API Key");
    key_->setPlaceholderText("API Key");
    key_->setEchoMode(QLineEdit::Password);
    key_->setMaxLength(4096);
    for (auto *input : {static_cast<QWidget *>(workspace_), static_cast<QWidget *>(provider_),
                        static_cast<QWidget *>(key_)})
        input->setSizePolicy(QSizePolicy::Ignored, QSizePolicy::Expanding);
    eye_->setCheckable(true);

    auto field = [&](const char *name) {
        auto *panel = new QWidget(form_);
        panel->setObjectName("welcomeField");
        panel->setProperty("field", QString::fromLatin1(name));
        auto *row = new QHBoxLayout(panel);
        row->setContentsMargins(8, 0, 4, 0);
        row->setSpacing(0);
        return row;
    };
    auto *workspaceRow = field("workspaceField");
    workspaceRow->addWidget(workspace_, 1);
    workspaceRow->addWidget(folder_);
    auto *providerRow = field("providerField");
    providerRow->addWidget(provider_, 1);
    providerRow->addWidget(keyArea_, 1);
    auto *keyLayout = new QHBoxLayout(keyArea_);
    keyLayout->setContentsMargins(4, 0, 0, 0);
    keyLayout->setSpacing(0);
    keyLayout->addWidget(key_, 1);
    keyLayout->addWidget(keyHint_, 1);
    keyLayout->addWidget(eye_);
    auto *workspaceLabel = new QLabel(copy(u8"工作空间"), form_);
    workspaceLabel->setObjectName("workspaceLabel");
    workspaceLabel->setBuddy(workspace_);
    auto *providerLabel = new QLabel(copy(u8"模型提供商"), form_);
    providerLabel->setObjectName("providerLabel");
    providerLabel->setBuddy(provider_);

    connect(folder_, &QToolButton::clicked, this, &WelcomeCard::chooseWorkspace);
    connect(provider_, QOverload<int>::of(&QComboBox::currentIndexChanged), this, [this] { updateProvider(); });
    connect(eye_, &QToolButton::toggled, this, &WelcomeCard::setKeyVisible);
    connect(key_, &QLineEdit::returnPressed, this, [this] { submit(); });
    connect(key_, &QLineEdit::textEdited, this, [this] { setError({}); showModels({}); queueRefresh(); });
    connect(network_, &QCheckBox::toggled, this, [this](bool allowed) {
        refresh_->setEnabled(allowed);
        if (!allowed)
            showModels({});
        queueRefresh();
    });
    connect(refresh_, &QToolButton::clicked, this, &WelcomeCard::refreshModels);
    refreshDelay_.setSingleShot(true);
    refreshDelay_.setInterval(450);
    connect(&refreshDelay_, &QTimer::timeout, this, &WelcomeCard::refreshModels);
    connect(enter_, &QToolButton::clicked, this, [this] { submit(); });
    setTabOrder(workspace_, folder_);
    setTabOrder(folder_, provider_);
    setTabOrder(provider_, key_);
    setTabOrder(key_, eye_);
    setTabOrder(eye_, network_);
    setTabOrder(network_, models_);
    setTabOrder(models_, refresh_);
    setTabOrder(refresh_, enter_);
    if (editing_) {
        setAccessibleName(copy(u8"模型设置"));
        enter_->setText(copy(u8"保存设置"));
        enter_->setAccessibleName(enter_->text());
        enter_->setToolTip(enter_->text());
    }
    updateProvider();
}

void WelcomeCard::arrange(const QSize &windowSize)
{
    const bool narrow = windowSize.width() <= 510;
    const bool compact = windowSize.height() <= 625 || windowSize.width() <= 670;
    const int pad = narrow ? (windowSize.width() <= 360 ? 16 : 20) : (compact ? 24 : 40);
    const int field = compact ? 44 : 48;
    const int group = compact ? 16 : 20;
    const int actionGap = compact ? 24 : 28;
    const int formHeight = 92 + 4 * field + group + actionGap;
    const int art = narrow ? (compact && windowSize.height() <= 625 ? 56 : 80) : 172;
    const int introHeight = narrow ? art + 24 : 0;
    const int desiredHeight = 2 * pad + formHeight + introHeight;
    const int width = std::min(656, windowSize.width() - 32);
    const int height = std::min(desiredHeight, windowSize.height() - 132);
    setGeometry((windowSize.width() - width) / 2, (windowSize.height() - height) / 2, width, height);
    scroll_->setGeometry(rect());
    const bool scroll = height < desiredHeight;
    scroll_->setVerticalScrollBarPolicy(scroll ? Qt::ScrollBarAlwaysOn : Qt::ScrollBarAlwaysOff);
    const int inner = width - (scroll ? style()->pixelMetric(QStyle::PM_ScrollBarExtent) : 0);
    body_->resize(inner, desiredHeight);
    const int split = narrow ? 0 : qRound(inner * (compact ? .31 : .36));
    const int mascotSize = narrow ? art : std::min(art, split - 32);
    mascot_->setGeometry(narrow ? (inner - art) / 2 : (split - mascotSize) / 2,
                         narrow ? pad : (desiredHeight - mascotSize) / 2,
                         mascotSize, mascotSize);
    static_cast<CardBody *>(body_)->setDivider(narrow ? QRect(pad, pad + art + 10, inner - 2 * pad, 1)
                                                    : QRect(split, pad, 1, formHeight));
    form_->setGeometry(split + pad, pad + introHeight, inner - split - 2 * pad, formHeight);
    const int formWidth = form_->width();
    form_->findChild<QLabel *>("workspaceLabel")->setGeometry(0, 0, formWidth, 22);
    workspace_->parentWidget()->setGeometry(0, 30, formWidth, field);
    const int modelY = 30 + field + group;
    auto *label = form_->findChild<QLabel *>("providerLabel");
    label->setGeometry(0, modelY, label->sizeHint().width(), 22);
    optional_->setGeometry(label->width() + 8, modelY, 45, 22);
    provider_->parentWidget()->setGeometry(0, modelY + 30, formWidth, field);
    network_->setGeometry(0, modelY + 32 + field, formWidth, 26);
    modelArea_->setGeometry(0, modelY + 62 + field, formWidth, field);
    const int noteY = modelY + 62 + 2 * field;
    error_->setGeometry(0, noteY, formWidth, actionGap);
    enter_->setGeometry(0, noteY + actionGap, formWidth, field);
    workspace_->parentWidget()->layout()->activate();
    updateWorkspaceText();
}

void WelcomeCard::setMaterial(MaterialState mode)
{
    mode_ = mode;
    update();
}

void WelcomeCard::paintEvent(QPaintEvent *)
{
    QPainter painter(this);
    painter.setRenderHint(QPainter::Antialiasing);
    const QRectF box = QRectF(rect()).adjusted(.5, .5, -.5, -.5);
    const auto outline = continuousOutline(box, 24);
    const bool glass = mode_ == MaterialState::SystemAcrylic || mode_ == MaterialState::CompositorBlur;
    QLinearGradient fill(box.topLeft(), box.bottomRight());
    fill.setColorAt(0, QColor(237, 255, 249, glass ? 202 : 255));
    fill.setColorAt(.57, QColor(252, 255, 255, glass ? 228 : 255));
    fill.setColorAt(1, QColor(227, 243, 251, glass ? 207 : 255));
    painter.fillPath(outline, fill);
    painter.save();
    painter.setClipPath(outline);
    QRectF wave(-width() * .55, height() * .78, width() * 1.02, height() * .7);
    QLinearGradient mint(wave.topLeft(), wave.bottomRight());
    mint.setColorAt(0, QColor(184, 232, 220, 175));
    mint.setColorAt(1, QColor(224, 248, 244, 48));
    painter.setPen(QPen(QColor(255, 255, 255, 210), 1.5));
    painter.setBrush(mint);
    painter.drawEllipse(wave);
    painter.restore();
    painter.setPen(QPen(QColor(255, 255, 255, 235), 1.5));
    painter.drawPath(outline);
}

void WelcomeCard::chooseWorkspace()
{
    const auto selection = QFileDialog::getExistingDirectory(this, copy(u8"选择空文件夹"),
        selectedWorkspace_, QFileDialog::ShowDirsOnly | QFileDialog::DontResolveSymlinks);
    if (selection.isEmpty())
        return;
    const auto error = WelcomeSetup::validateWorkspace(selection, true);
    setError(error);
    if (!error.isEmpty())
        return;
    selectedWorkspace_ = QDir::cleanPath(selection);
    updateWorkspaceText();
}

void WelcomeCard::updateWorkspaceText()
{
    const auto path = QDir::toNativeSeparators(selectedWorkspace_);
    const auto visible = selectedWorkspace_ == setup_.defaultWorkspace()
        ? QStringLiteral("~/.miaowu") : workspace_->fontMetrics().elidedText(
            path, Qt::ElideMiddle, std::max(0, workspace_->width() - 12));
    workspace_->setText(visible);
    workspace_->setCursorPosition(0);
    workspace_->setToolTip(path);
}

void WelcomeCard::updateProvider()
{
    cancelRefresh();
    key_->clear();
    eye_->setChecked(false);
    setKeyVisible(false);
    setError({});
    const auto index = provider_->currentIndex();
    if (index < 0 || index >= welcomeProviders().size())
        return;
    const auto &provider = welcomeProviders().at(index);
    const auto listEndpoint = setup_.catalog().endpointFor(provider.id);
    const auto previous = editing_ ? setup_.providerConfiguration(provider.id) : QJsonObject{};
    {
        const QSignalBlocker block(network_);
        network_->setChecked(!listEndpoint.isEmpty() && previous.value("listEndpoint").toString() == listEndpoint.toString());
    }
    network_->setEnabled(!listEndpoint.isEmpty());
    refresh_->setEnabled(network_->isChecked());
    models_->clear();
    for (const auto &model : provider.models)
        models_->addItem(model.id);
    const auto savedModel = previous.value("model").toString();
    if (!savedModel.isEmpty())
        models_->setCurrentText(savedModel);
    bool stale = true;
    bool refreshing = false;
    if (network_->isChecked()) {
        const auto ref = previous.value("credentialRef").toString();
        if (!ref.isEmpty()) {
            const mw::model::CatalogScope scope{provider.id, "default", ref};
            refreshing = setup_.catalogCache().refreshing(scope);
            const auto snapshot = setup_.catalogCache().restore(scope);
            if (const auto *cached = std::get_if<std::optional<mw::model::CatalogSnapshot>>(&snapshot);
                cached && cached->has_value()) {
                showModels((*cached)->models);
                stale = (*cached)->isStale(QDateTime::currentMSecsSinceEpoch(), 24 * 60 * 60 * 1000);
                const auto updated = QDateTime::fromMSecsSinceEpoch((*cached)->fetchedAtMs).toString("MM-dd HH:mm");
                setError((stale ? copy(u8"账号列表待更新 · ") : copy(u8"账号列表 · ")) + updated);
            }
        }
    }
    models_->setEnabled(!provider.id.isEmpty());
    optional_->setVisible(provider.id.isEmpty());
    keyArea_->setVisible(!provider.id.isEmpty());
    const bool acceptsKey = provider.configuredPreset() || !listEndpoint.isEmpty();
    key_->setVisible(acceptsKey);
    eye_->setVisible(acceptsKey);
    keyHint_->setVisible(!acceptsKey);
    keyHint_->setText(copy(u8"仅供预览"));
    key_->setPlaceholderText(editing_ && !previous.isEmpty() ? copy(u8"留空沿用已保存密钥") : "API Key");
#ifndef Q_OS_WIN
    key_->setToolTip(copy(u8"密钥仅在本次运行中使用"));
#endif
    if (refreshing)
        refreshModels();
    else if (stale)
        queueRefresh();
}

void WelcomeCard::queueRefresh()
{
    cancelRefresh();
    if (network_->isChecked())
        refreshDelay_.start();
}

void WelcomeCard::cancelRefresh()
{
    ++refreshGeneration_;
    refreshDelay_.stop();
    setup_.catalog().cancel(refreshRequest_);
    refreshRequest_ = 0;
}

void WelcomeCard::showModels(const QList<mw::model::ListedModel> &listed)
{
    if (provider_->currentIndex() < 0)
        return;
    const auto previous = models_->currentText();
    const auto &provider = welcomeProviders().at(provider_->currentIndex());
    models_->clear();
    for (const auto &entry : listed) {
        models_->addItem(entry.id);
        const auto known = std::any_of(provider.models.begin(), provider.models.end(),
            [&](const WelcomeModel &model) { return model.id == entry.id; });
        if (!known) {
            if (auto *model = qobject_cast<QStandardItemModel *>(models_->model())) {
                auto *item = model->item(models_->count() - 1);
                item->setEnabled(false);
                item->setToolTip(copy(u8"账号可见，待核对对话接入"));
            }
        }
    }
    for (const auto &entry : provider.models)
        if (models_->findText(entry.id) < 0)
            models_->addItem(entry.id);
    if (!previous.isEmpty() && models_->findText(previous) >= 0)
        models_->setCurrentText(previous);
    else if (!provider.models.isEmpty())
        models_->setCurrentText(provider.models.first().id);
    else
        models_->clearEditText();
}

void WelcomeCard::refreshModels()
{
    if (!network_->isChecked() || provider_->currentIndex() < 0)
        return;
    const auto &provider = welcomeProviders().at(provider_->currentIndex());
    const auto previous = setup_.providerConfiguration(provider.id);
    const auto destination = setup_.catalog().endpointFor(provider.id).toString();
    const auto oldDestination = previous.value("listEndpoint").toString();
    auto credential = key_->text().toUtf8();
    if (credential.isEmpty() && editing_ && (oldDestination.isEmpty() || oldDestination == destination))
        credential = setup_.credential(provider.id);
    if (credential.isEmpty()) {
        setError(copy(u8"填写密钥后自动获取模型列表"));
        return;
    }
    cancelRefresh();
    const auto generation = refreshGeneration_;
    setError(copy(u8"正在获取模型列表"));
    const auto display = [this, card = QPointer<WelcomeCard>(this), generation](const QList<mw::model::ListedModel> *list) {
        if (!card || generation != refreshGeneration_)
            return;
        refreshRequest_ = 0;
        if (!list) {
            setError(copy(u8"获取失败，可使用本地预设或重试"));
            return;
        }
        const auto selected = models_->currentText();
        const bool removed = !selected.isEmpty() && std::none_of(list->begin(), list->end(),
            [&](const mw::model::ListedModel &model) { return model.id == selected; });
        showModels(*list);
        setError(list->isEmpty() ? copy(u8"服务未返回模型，已保留本地预设")
            : removed ? copy(u8"账号列表未返回当前模型，请核对")
                      : copy(u8"账号列表 · ") + QDateTime::currentDateTime().toString("MM-dd HH:mm"));
    };
    const auto ref = previous.value("credentialRef").toString();
    if (editing_ && key_->text().isEmpty() && !ref.isEmpty() && destination == oldDestination) {
        const auto started = setup_.catalogCache().refresh({provider.id, "default", ref}, true, credential,
            [display](mw::core::Result<mw::model::CatalogSnapshot> result) {
                const auto *snapshot = std::get_if<mw::model::CatalogSnapshot>(&result);
                display(snapshot ? &snapshot->models : nullptr);
            });
        if (!std::holds_alternative<std::monostate>(started))
            display(nullptr);
        return;
    }
    const auto request = setup_.catalog().refresh(provider.id, true, credential,
        [display](mw::core::Result<QList<mw::model::ListedModel>> result) {
            display(std::get_if<QList<mw::model::ListedModel>>(&result));
        });
    if (const auto *id = std::get_if<quint64>(&request))
        refreshRequest_ = *id;
    else
        setError(copy(u8"无法获取列表，请检查凭据和提供商配置"));
}

void WelcomeCard::setKeyVisible(bool visible)
{
    key_->setEchoMode(visible ? QLineEdit::Normal : QLineEdit::Password);
    eye_->setAccessibleName(copy(visible ? u8"隐藏密钥" : u8"显示密钥"));
    eye_->setToolTip(eye_->accessibleName());
}

void WelcomeCard::setError(const QString &message)
{
    error_->setText(message);
    error_->setToolTip(message);
}

void WelcomeCard::submit(bool skipModel)
{
    if (skipModel)
        provider_->setCurrentIndex(0);
    const auto id = welcomeProviders().at(provider_->currentIndex()).id;
    const auto endpoint = network_->isChecked() ? setup_.catalog().endpointFor(id).toString() : QString{};
    const bool changedCredential = !key_->text().isEmpty();
    const auto oldEndpoint = setup_.providerConfiguration(id).value("listEndpoint").toString();
    const auto error = setup_.save(selectedWorkspace_, id, key_->text(), models_->currentText().trimmed(),
                                   endpoint, editing_);
    setError(error);
    if (!error.isEmpty())
        return;
    cancelRefresh();
    if (!endpoint.isEmpty() && (changedCredential || endpoint != oldEndpoint))
        setup_.refreshSavedModelList(id);
    key_->clear();
    setKeyVisible(false);
    finished_();
}

}
