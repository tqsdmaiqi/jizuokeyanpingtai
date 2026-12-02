"""储层物性预测算法。

用途：预测孔隙度、渗透率等储层物性参数。
类型：回归预测。
核心模型：BRT/GBRT 回归，配合 MinMaxScaler 和网格搜索。
输出：储层物性预测结果和 MAPE 指标。
"""

import gc
import os
import uuid

import joblib
import numpy as np
import pandas as pd
from sklearn.ensemble import GradientBoostingRegressor
from sklearn.model_selection import GridSearchCV
from sklearn.preprocessing import MinMaxScaler
from .support import KldException, ModelService, get_config, kld

class ReservoirProperties(object):
    def __init__(self,user_id):
        self.user_id = user_id
        self.x_scaler_suffix='_x_scaler'
        self.y_scaler_suffix='_y_scaler'

    def train(self,df_train,df_validation,model_entity,model_info):
        self.model_name = f'{self.user_id}_RP_{uuid.uuid4()}'
        self.x_scaler_name = f'{self.model_name}{self.x_scaler_suffix}'
        self.y_scaler_name = f'{self.model_name}{self.y_scaler_suffix}'
        x_train = df_train.iloc[:,1:-1].values
        y_train = df_train.iloc[:,-1].values

        x_validation = df_validation.iloc[:,1:-1].values
        y_validation = df_validation.iloc[:,-1].values

        # 对训练集和测试集进行数据预处理——归一化
        x_scaler = MinMaxScaler()
        x_scaler.fit(x_train)
        x_train_scaled = x_scaler.transform(x_train)
        x_test_scaled = x_scaler.transform(x_validation)

        # 训练BRT回归模型
        # param_grid = {
        #     'n_estimators': [200, 400, 600, 800],
        #     'learning_rate': [0.01, 0.03, 0.05, 0.1],
        #     'max_depth': [2, 3, 4],
        #     'subsample': [0.6, 0.8, 1.0],
        #     'min_samples_leaf': [3, 5, 10]
        # }

        param_grid = {
            'n_estimators': [200, 400],
            'learning_rate': [0.01, 0.03],
            'max_depth': [2, 3],
            'subsample': [0.6, 0.8],
            'min_samples_leaf': [3, 5]
        }

        gbr = GradientBoostingRegressor(
            max_features='sqrt',
            random_state=42
        )

        grid = GridSearchCV(
            estimator=gbr,
            param_grid=param_grid,
            scoring='r2',  # 与论文一致
            cv=5,  # 5 折交叉验证（关键）
            n_jobs=-1
        )
        gc.collect()
        grid.fit(x_train_scaled, y_train)


        # 用最优参数的模型继续后续流程
        best_model = grid.best_estimator_

        print("BRT 最优参数：", grid.best_params_)
        print("交叉验证最优 R2：", grid.best_score_)

        predict_datax = x_validation
        predict_data_scaled = x_scaler.transform(predict_datax)
        y_pred = best_model.predict(predict_data_scaled)

        validation_mape = np.mean(np.abs((y_validation - y_pred) / y_validation))
        print('测试集MAPE:', validation_mape)

        model_entity.model_code=self.model_name
        model_entity.evaluation_metric="mape"
        model_entity.score=validation_mape

        cfg=get_config()

        x_scaler_path = f'{cfg.model.path}/{self.x_scaler_name}'
        os.makedirs(os.path.dirname(x_scaler_path), exist_ok=True)
        joblib.dump(x_scaler, x_scaler_path)

        model_path=f'{cfg.model.path}/{self.model_name}.joblib'

        joblib.dump(best_model, model_path)

        ModelService.create(model_entity,model_info)

        return model_entity.id,validation_mape

    def predict(self,id,df):
        model_entity = ModelService.query_by_id(id)

        if model_entity is None:
            e = KldException("模型对象不存在，请确认模型id是否正确", kld.ErrorCode.ResourceNotFound)
            raise e
        model_id = model_entity.model_code
        self.model_name= model_id
        self.x_scaler_name=f'{self.model_name}{self.x_scaler_suffix}'
        # self.y_scaler_name=f'{self.model_name}{self.y_scaler_suffix}'

        cfg=get_config()

        model_path=os.path.join(cfg.model.path,f'{self.model_name}.joblib')
        if not os.path.exists(model_path):
            e=KldException("模型不存在，请确认模型id是否正确",kld.ErrorCode.ResourceNotFound)
            raise e
        x_scaler_id=f'{cfg.model.path}/{self.x_scaler_name}'
        if not os.path.exists(x_scaler_id):
            e = KldException("模型不存在，请确认模型id是否正确", kld.ErrorCode.ResourceNotFound)
            raise e

        # y_scaler_id=f'{config.get_model_path()}/{self.y_scaler_name}'
        # if not os.path.exists(y_scaler_id):
        #     e = KldException("模型不存在，请确认模型id是否正确", kld.ErrorCode.ResourceNotFound)
        #     raise e

        x_scaler_fit = joblib.load(x_scaler_id)
        # y_scaler_fit = joblib.load(y_scaler_id)
        model=joblib.load(model_path)
        x_dataset_data = x_scaler_fit.transform(df.iloc[:, 1:])

        y_pred = model.predict(x_dataset_data)
        # y_result=y_scaler_fit.inverse_transform(y_pred)
        df_result=pd.concat([df.iloc[:,0],pd.DataFrame(y_pred,columns=[model_entity.target_logging])],axis=1)

        return df_result


