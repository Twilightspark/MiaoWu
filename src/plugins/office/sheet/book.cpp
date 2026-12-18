#include "book.h"
#include <QJsonArray>
#include <QRegularExpression>
#include <QSet>
#include <cmath>

namespace mw::office::sheet {
using namespace core;
namespace {
const Error invalid{ErrorCode::Invalid,"Invalid or oversized sheet"};
constexpr int cellLimit=10000;

std::optional<double> parseNumber(const QString &text)
{
    static const QRegularExpression pattern(R"(\A[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[Ee][+-]?[0-9]+)?\z)");
    if (!pattern.match(text).hasMatch())
        return {};
    bool ok=false;
    const auto result=text.toDouble(&ok);
    return ok && std::isfinite(result) ? std::optional<double>(result) : std::nullopt;
}

std::optional<double> value(const Table &sheet,Address where,QSet<Address> &pending,int &budget)
{
    if (--budget<0 || pending.size()>=24 || pending.contains(where))
        return {};
    const auto it=sheet.constFind(where);
    if (it==sheet.constEnd())
        return {};
    if (it->kind==Kind::Number)
        return it->number;
    if (it->kind!=Kind::Formula)
        return {};
    pending.insert(where);
    auto formula=it->formula.toUpper().remove(' ');
    if (formula.startsWith('='))
        formula.remove(0,1);
    std::optional<double> calculated;
    static const QRegularExpression sum(R"(\ASUM\(([A-Z]+[1-9][0-9]*):([A-Z]+[1-9][0-9]*)\)\z)");
    static const QRegularExpression arithmetic(R"(\A([A-Z]+[1-9][0-9]*)([+-])([A-Z]+[1-9][0-9]*)\z)");
    if (auto match=sum.match(formula);match.hasMatch()) {
        const auto first=address(match.captured(1)), last=address(match.captured(2));
        if (first && last && first->first<=last->first && first->second<=last->second &&
            qint64(last->first-first->first+1)*(last->second-first->second+1)<=budget) {
            double total=0;
            bool known=true;
            for (int row=first->first;row<=last->first && known;++row) {
                for (int col=first->second;col<=last->second && known;++col) {
                    const auto part=value(sheet,{row,col},pending,budget);
                    known=part.has_value();
                    if (known)
                        total+=*part;
                }
            }
            if (known && std::isfinite(total))
                calculated=total;
        }
    } else if (auto match=arithmetic.match(formula);match.hasMatch()) {
        const auto left=address(match.captured(1)),right=address(match.captured(3));
        if (left && right) {
            const auto a=value(sheet,*left,pending,budget),b=value(sheet,*right,pending,budget);
            if (a && b) {
                const auto answer=match.captured(2)=="+" ? *a+*b : *a-*b;
                if (std::isfinite(answer))
                    calculated=answer;
            }
        }
    }
    pending.remove(where);
    if (calculated && it->number && std::abs(*it->number-*calculated)>1e-12*qMax(1.0,std::abs(*calculated)))
        return {};
    return calculated;
}
}

bool validTab(const QString &name)
{
    static const QRegularExpression bad(R"([\x00-\x1f:\[\]*/?\\])");
    return !name.isEmpty() && name.size()<=31 && !name.startsWith('\'') && !name.endsWith('\'') &&
        !bad.match(name).hasMatch();
}

std::optional<Address> address(const QString &ref)
{
    static const QRegularExpression grammar(R"(\A([A-Z]{1,3})([1-9][0-9]{0,6})\z)");
    const auto match=grammar.match(ref);
    if (!match.hasMatch())
        return {};
    int col=0;
    for (const auto letter : match.captured(1))
        col=col*26+letter.unicode()-'A'+1;
    const int row=match.captured(2).toInt();
    return col<=16384 && row<=1048576 ? std::optional<Address>(Address{row,col}) : std::nullopt;
}

QString label(Address address)
{
    QString col;
    auto number=address.second;
    while (number>0) {
        --number;
        col.prepend(QChar('A'+number%26));
        number/=26;
    }
    return col+QString::number(address.first);
}

Result<Workbook> readCsv(QByteArray bytes)
{
    if (bytes.size()>2*1024*1024)
        return invalid;
    if (bytes.startsWith("\xef\xbb\xbf"))
        bytes.remove(0,3);
    const auto data=QString::fromUtf8(bytes);
    if (data.toUtf8()!=bytes || data.contains(QChar(0)))
        return invalid;
    Table sheet;
    int row=1,col=1,count=0;
    enum class State { Start, Text, Quoted, Closed };
    State state=State::Start;
    QString field;
    auto append=[&]() {
        if (++count>cellLimit || col>16384)
            return false;
        if (!field.isEmpty() || state==State::Closed) {
            const auto digits=parseNumber(field);
            sheet.insert({row,col},digits ? Cell{Kind::Number,{}, {},digits} : Cell{Kind::Text,field,{},{}});
        }
        field.clear();
        ++col;
        state=State::Start;
        return true;
    };
    for (int i=0;i<data.size();++i) {
        const auto ch=data.at(i);
        if (state==State::Quoted) {
            if (ch=='"')
                state=State::Closed;
            else
                field+=ch;
        } else if (state==State::Closed && ch=='"') {
            field+=ch;
            state=State::Quoted;
        } else if (ch==',' || ch=='\r' || ch=='\n') {
            if (!append())
                return invalid;
            if (ch!=',') {
                if (ch=='\r' && i+1<data.size() && data.at(i+1)=='\n')
                    ++i;
                ++row;
                col=1;
            }
        } else if (ch=='"' && state==State::Start) {
            state=State::Quoted;
        } else if (ch=='"' || state==State::Closed) {
            return invalid;
        } else {
            state=State::Text;
            field+=ch;
        }
        if (field.size()>32767)
            return invalid;
    }
    if (state==State::Quoted || ((col>1 || state!=State::Start) && !append()))
        return invalid;
    return Workbook{{"CSV",sheet}};
}

std::optional<double> calculate(const Table &sheet,Address position)
{
    QSet<Address> pending;
    int budget=10000;
    return value(sheet,position,pending,budget);
}

QJsonObject describe(const Table &sheet,Address where)
{
    const auto it=sheet.constFind(where);
    if (it==sheet.constEnd())
        return {{"cell",label(where)},{"kind","missing"}};
    const auto &cell=it.value();
    const QJsonObject base{{"cell",label(where)}};
    auto result=base;
    switch(cell.kind) {
    case Kind::Text: result["kind"]="text";result["text"]=cell.text;break;
    case Kind::Date: result["kind"]="date";result["date"]=cell.text;break;
    case Kind::Boolean: result["kind"]="boolean";result["value"]=cell.text=="true";break;
    case Kind::Error: result["kind"]="error";result["error"]=cell.text;break;
    case Kind::Number:
        result["kind"]="number";
        if (cell.number) result["value"]=*cell.number;
        break;
    case Kind::Formula:
        result["kind"]="formula";
        result["formula"]=cell.formula;
        if (cell.number) result["cached"]=*cell.number;
        if (const auto resolved=calculate(sheet,where)) {
            result["value"]=*resolved;
            result["confidence"]="recalculated";
        } else {
            result["confidence"]="unknown";
        }
        break;
    }
    return result;
}

QJsonObject diff(const Table &previous,const Table &current)
{
    QMap<Address,bool> positions;
    for (auto it=previous.constBegin();it!=previous.constEnd();++it) positions.insert(it.key(),true);
    for (auto it=current.constBegin();it!=current.constEnd();++it) positions.insert(it.key(),true);
    QJsonArray differences;
    int count=0;
    for (auto at=positions.constBegin();at!=positions.constEnd();++at) {
        const auto before=describe(previous,at.key()),after=describe(current,at.key());
        if (before!=after) {
            ++count;
            if (differences.size()<32)
                differences.append(QJsonObject{{"before",before},{"after",after}});
        }
    }
    return {{"count",count},{"changes",differences},{"truncated",count>differences.size()}};
}
}
